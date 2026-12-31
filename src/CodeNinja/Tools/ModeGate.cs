using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>Write scopes are not a security boundary: they cannot restrict writes made through a shell.</summary>
public sealed class ModeGate
{
    public static readonly IReadOnlyList<string> PlanScope = [".agents/plans/**"];
    private static readonly IReadOnlyList<string> _defaultEditScope = ["**"];
    private readonly HashSet<string>? _allowedTools;
    private readonly bool _allowsAdditionalDirectories;
    private readonly IReadOnlyList<Regex> _editScope;
    private readonly IReadOnlyList<IReadOnlyList<Regex>> _inheritedScopes;
    private readonly IReadOnlyList<Regex> _planScope;

    private volatile string[] _additionalDirectories;
    private volatile AgentMode _mode = AgentMode.Ask;

    public ModeGate(
        string projectRoot,
        IEnumerable<string>? readOnlyPrefixes = null,
        IEnumerable<string>? editScope = null,
        int delegationDepth = 0,
        IEnumerable<IEnumerable<string>>? inheritedScopes = null,
        IEnumerable<string>? allowedTools = null,
        IEnumerable<string>? powerShellReadOnlyPrefixes = null,
        IEnumerable<string>? additionalDirectories = null,
        IEnumerable<string>? zshReadOnlyPrefixes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ProjectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        ReadOnlyPrefixes = (readOnlyPrefixes ?? BashToolSettings.DefaultReadOnlyPrefixes).ToList();
        ZshReadOnlyPrefixes = (zshReadOnlyPrefixes ?? ZshToolSettings.DefaultReadOnlyPrefixes).ToList();
        PowerShellReadOnlyPrefixes = (powerShellReadOnlyPrefixes ?? PowerShellToolSettings.DefaultReadOnlyPrefixes).ToList();
        _planScope = PlanScope.Select(GlobToRegex).ToList();
        var ownScope = (editScope ?? _defaultEditScope).ToArray();
        _editScope = ownScope.Select(GlobToRegex).ToList();
        IReadOnlyList<string>[] writeScopes = [ownScope, .. (inheritedScopes ?? []).Select(s => (IReadOnlyList<string>)s.ToArray())];
        WriteScopes = writeScopes;

        _inheritedScopes = WriteScopes.Select(s => (IReadOnlyList<Regex>)s.Select(GlobToRegex).ToArray()).ToArray();
        _allowsAdditionalDirectories = WriteScopes.All(static scope => scope.Count == 1 && scope[0] == "**");
        _additionalDirectories = AdditionalDirectoryPaths.Deduplicate(additionalDirectories ?? [], ProjectRoot).ToArray();
        DelegationDepth = delegationDepth;
        _allowedTools = allowedTools is null ? null : new HashSet<string>(allowedTools, StringComparer.Ordinal);
    }

    private int DelegationDepth { get; }
    public IReadOnlyList<IReadOnlyList<string>> WriteScopes { get; }

    /// <summary>Additional directories must not widen an explicit or inherited write scope.</summary>
    public IReadOnlyList<string> AdditionalDirectories => _additionalDirectories;

    public void SetAdditionalDirectories(IEnumerable<string> directories)
    {
        ArgumentNullException.ThrowIfNull(directories);
        _additionalDirectories = AdditionalDirectoryPaths.Deduplicate(directories, ProjectRoot).ToArray();
    }

    /// <summary>The REPL sets this only between turns so all calls in a turn use the same mode.</summary>
    public AgentMode Mode
    {
        get => _mode;
        set => _mode = value;
    }

    public IReadOnlyList<string> ReadOnlyPrefixes { get; }

    public IReadOnlyList<string> ZshReadOnlyPrefixes { get; }

    public IReadOnlyList<string> PowerShellReadOnlyPrefixes { get; }

    public string ProjectRoot { get; }

    internal bool Restricted { get; init; }
    internal IReadOnlySet<string>? HarnessTools { get; init; }
    internal bool VerifyEnabled { get; init; }
    internal string? ShellTool { get; init; }

    // Exposure is stable for the run; Check also enforces the current (possibly reduced) wake mode.
    internal bool HasVerifyAccess => VerifyEnabled && !Restricted && ShellTool is { } shell && Shells.IsTool(shell) &&
        (HarnessTools is null || HarnessTools.Contains(VerifyToolSettings.ToolName) && HarnessTools.Contains(shell)) &&
        (_allowedTools is null || _allowedTools.Contains(VerifyToolSettings.ToolName) && _allowedTools.Contains(shell));

    private bool AllowsRestrictedFile(AIFunction function, AIFunctionArguments arguments)
    {
        if (function.Name is not (ReadTool.Name or WriteTool.Name or EditTool.Name or DeleteTool.Name)
            || !ToolArgs.TryGetAbsoluteFilePath(arguments, out var path, out _))
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(path);
            if (ProjectPaths.TryRelative(ProjectRoot, full) is not { Length: > 0 } relative)
            {
                return false;
            }

            var current = ProjectRoot;
            foreach (var part in relative.Split('/'))
            {
                current = Path.Combine(current, part);
                var entry = new FileInfo(current);
                if (entry.LinkTarget is not null || (int)entry.Attributes != -1 && entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException)
        {
            return false;
        }
    }

    // Keep this side-effect free: the invoker checks again if a hook rewrites the arguments.
    public string? Check(AIFunction function, AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(arguments);

        if (HarnessTools is not null && function.Name != InvalidToolCallTool.Name && !HarnessTools.Contains(function.Name))
        {
            return "tool call blocked: tool is not exposed by the active harness";
        }

        if (Restricted && !AllowsRestrictedFile(function, arguments))
        {
            return "tool call blocked: restricted projects allow only files under the project root without links";
        }

        if (function.Name == "Agent" && DelegationDepth >= 1)
        {
            return "tool call blocked: sub-agents cannot delegate below depth one";
        }

        var requestInput = function.Name == RequestInputTool.Name;
        if (requestInput && DelegationDepth == 0)
        {
            return RequestInputTool.RootBlockedResult;
        }

        // RequestInput is control flow, not work: a type's tools list (often Claude tool names only) never blocks it.
        if (_allowedTools is not null && !requestInput)
        {
            // Discovery is local and can expose only aliases permitted to this agent.
            // McpCall reaches this check as the resolved operation, never as the wrapper.
            var allowed = function is ToolFunction { Name: McpTools.DiscoverName, Catalog: { } catalog }
                ? catalog.Names.All(_allowedTools.Contains)
                : _allowedTools.Contains(function.Name);
            if (!allowed)
            {
                return $"tool call blocked: tool '{function.Name}' is not allowed by the agent type";
            }
        }

        var mode = _mode;
        if (function.Name == VerifyToolSettings.ToolName)
        {
            if (mode != AgentMode.Edit)
            {
                return $"tool call blocked: not available in {mode.ToWire()} mode";
            }
            return HasVerifyAccess ? null : "tool call blocked: Verify requires live or snapshot verification and access to the selected shell";
        }

        var access = ToolFunction.GetAccess(function);

        if (access == ToolAccess.Read)
        {
            return null;
        }

        var pathArgs = PathArgs(function);

        if (access == ToolAccess.Write && pathArgs.Count > 0)
        {
            return CheckWrite(mode, pathArgs, arguments);
        }

        return CheckExec(mode, function, arguments);
    }

    public string? PlanWritePath(AIFunction function, AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(arguments);

        if (_mode != AgentMode.Plan || ToolFunction.GetAccess(function) != ToolAccess.Write || function.Name == DeleteTool.Name)
        {
            return null;
        }

        var pathArgs = PathArgs(function);
        string? last = null;
        foreach (var argName in pathArgs)
        {
            var relative = RelativeToRoot(ToolArgs.GetString(arguments, argName));

            if (relative == null || !_planScope.Any(glob => glob.IsMatch(relative)) ||
                !_inheritedScopes.All(scope => scope.Any(glob => glob.IsMatch(relative))))
            {
                return null;
            }

            last = relative;
        }

        return last;
    }

    private string? CheckExec(AgentMode mode, AIFunction function, AIFunctionArguments arguments)
    {
        if (mode == AgentMode.Edit)
        {
            return null;
        }

        if (string.Equals(function.Name, BashTool.Name, StringComparison.Ordinal))
        {
            return BashReadOnlyCheck.IsReadOnly(ToolArgs.GetString(arguments, "command"), ReadOnlyPrefixes)
                ? null
                : $"tool call blocked: not available in {mode.ToWire()} mode: Bash runs only read-only commands starting with one of: " +
                  $"{string.Join(", ", ReadOnlyPrefixes)} (without $(, backticks, or unquoted ; | & > < or newlines)";
        }

        if (function.Name == ZshTool.Name)
        {
            return BashReadOnlyCheck.IsReadOnly(ToolArgs.GetString(arguments, "command"), ZshReadOnlyPrefixes, zsh: true)
                ? null
                : $"tool call blocked: not available in {mode.ToWire()} mode: Zsh runs only read-only commands starting with one of: " +
                  $"{string.Join(", ", ZshReadOnlyPrefixes)} (without unescaped $ outside single quotes, $(, backticks, or unquoted ; | & > < ( ) {{ }} or newlines)";
        }

        if (string.Equals(function.Name, PowerShellTool.Name, StringComparison.Ordinal))
        {
            return PowerShellReadOnlyCheck.IsReadOnly(ToolArgs.GetString(arguments, "command"), PowerShellReadOnlyPrefixes)
                ? null
                : $"tool call blocked: not available in {mode.ToWire()} mode: PowerShell runs only read-only commands starting with one of: " +
                  $"{string.Join(", ", PowerShellReadOnlyPrefixes)} (without $ outside single quotes, backticks, curly quotes, " +
                  "or unquoted ; | & > < ( ) { } or newlines)";
        }

        return $"tool call blocked: not available in {mode.ToWire()} mode";
    }

    // An operator restore is between turns: use the newly selected mode, not the last model turn's mode.
    internal bool AllowsRestore(AgentMode mode, string path, bool deleting) =>
        !Restricted && mode == AgentMode.Edit && ProjectPaths.TryRelative(ProjectRoot, path) is { Length: > 0 } &&
        (_allowedTools is null || _allowedTools.Contains(deleting ? DeleteTool.Name : WriteTool.Name)) &&
        (HarnessTools is null || HarnessTools.Contains(deleting ? DeleteTool.Name : WriteTool.Name)) &&
        CheckWrite(mode, ["file_path"], new AIFunctionArguments { ["file_path"] = path }) is null;

    private string? CheckWrite(AgentMode mode, IReadOnlyList<string> pathArgs, AIFunctionArguments arguments)
    {
        if (mode == AgentMode.Ask)
        {
            return "tool call blocked: not available in ask mode";
        }

        var scope = mode == AgentMode.Plan ? _planScope : _editScope;
        foreach (var argName in pathArgs)
        {
            var value = ToolArgs.GetString(arguments, argName);
            var inProject = InScope(value, scope) && _inheritedScopes.All(inherited => InScope(value, inherited));

            if (!inProject && !(mode == AgentMode.Edit && _allowsAdditionalDirectories && IsInAdditionalDirectory(value)))
            {
                return mode == AgentMode.Plan
                    ? "tool call blocked: not available in plan mode"
                    : $"error: {Describe(value, argName)} is outside the write scope";
            }
        }

        return null;
    }

    private bool IsInAdditionalDirectory(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var dirs = _additionalDirectories;
        if (dirs.Length == 0)
        {
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(value, ProjectRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        foreach (var dir in dirs)
        {
            if (ProjectPaths.TryRelative(dir, full) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static string Describe(string? value, string argName)
    {
        return string.IsNullOrEmpty(value) ? $"(empty {argName})" : DisplayText.OneLine(value);
    }

    private bool InScope(string? value, IReadOnlyList<Regex> scope)
    {
        var relative = RelativeToRoot(value);

        return relative != null && scope.Any(glob => glob.IsMatch(relative));
    }

    private string? RelativeToRoot(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(value, ProjectRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        return ProjectPaths.TryRelative(ProjectRoot, full);
    }

    private static IReadOnlyList<string> PathArgs(AIFunction function)
    {
        if (!function.AdditionalProperties.TryGetValue(ToolFunction.PathArgsKey, out var value) || value is null)
        {
            return [];
        }

        return value switch
        {
            string single when !string.IsNullOrWhiteSpace(single) => [single],
            IEnumerable<string> many => many.Where(n => !string.IsNullOrWhiteSpace(n)).ToList(),
            _ => []
        };
    }

    private static Regex GlobToRegex(string glob)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(glob);
        var pattern = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            if (glob[i] == '*' && IsAt(glob, i + 1, '*'))
            {
                i++;
                if (IsAt(glob, i + 1, '/'))
                {
                    // The slash must be optional too: "**/" can match zero segments.
                    i++;
                    pattern.Append("(?:.*/)?");
                }
                else
                {
                    pattern.Append(".*");
                }
            }
            else
            {
                pattern.Append(SegmentPattern(glob[i]));
            }
        }

        pattern.Append('$');

        return new Regex(pattern.ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    private static bool IsAt(string glob, int index, char c)
    {
        return index < glob.Length && glob[index] == c;
    }

    private static string SegmentPattern(char c)
    {
        return c switch
        {
            '*' => "[^/]*",
            '?' => "[^/]",
            _ => Regex.Escape(c.ToString())
        };
    }
}
