using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     The mode gate: decides each tool call from (mode, writeScope) using <c>cn.access</c>/<c>cn.pathArgs</c>.
///     <c>read</c> is allowed in every mode except that children cannot invoke <c>Agent</c> and the root cannot invoke
///     <c>RequestInput</c>, which an agent type's <c>tools</c> list never blocks; <c>write</c> needs every path argument inside the mode's write scope (ask has
///     none, plan has <c>.agents/plans/**</c>, edit has <c>**</c> unless a scope is passed to the constructor). Supplied and inherited scopes also restrict plan writes; <c>exec</c> (including a
///     tool without <c>cn.access</c>, or a <c>write</c> tool without <c>cn.pathArgs</c>) is allowed in edit only, except that
///     ask/plan allow a read-only <c>Bash</c> or <c>PowerShell</c> command. Not a security boundary: writes made through a
///     shell tool are not enforced.
/// </summary>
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
        IEnumerable<string>? additionalDirectories = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ProjectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        ReadOnlyPrefixes = (readOnlyPrefixes ?? BashToolSettings.DefaultReadOnlyPrefixes).ToList();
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

    /// <summary>
    ///     The normalized additional directories (<c>--add-dir</c>/<c>/add-dir</c>) where edit-mode writes are also allowed
    ///     when no explicit write scope restricts the gate.
    /// </summary>
    public IReadOnlyList<string> AdditionalDirectories => _additionalDirectories;

    /// <summary>Replaces the gate's additional directories atomically, normalizing and deduplicating them.</summary>
    public void SetAdditionalDirectories(IEnumerable<string> directories)
    {
        ArgumentNullException.ThrowIfNull(directories);
        _additionalDirectories = AdditionalDirectoryPaths.Deduplicate(directories, ProjectRoot).ToArray();
    }

    /// <summary>
    ///     The mode calls are gated by. The REPL sets it only between turns, so a turn is never gated by two modes.
    /// </summary>
    public AgentMode Mode
    {
        get => _mode;
        set => _mode = value;
    }

    /// <summary>The <c>Bash</c> read-only prefixes.</summary>
    public IReadOnlyList<string> ReadOnlyPrefixes { get; }

    /// <summary>The <c>PowerShell</c> read-only prefixes.</summary>
    public IReadOnlyList<string> PowerShellReadOnlyPrefixes { get; }

    /// <summary>
    ///     The normalized project root (no trailing separator) that write scopes are relative to.
    /// </summary>
    public string ProjectRoot { get; }

    /// <summary>
    ///     Decides one call; re-callable (the invoker re-runs it after a hook rewrites the input).
    ///     Returns null when the call may run, otherwise a one-line <c>tool call blocked:</c> or <c>error:</c> result.
    /// </summary>
    public string? Check(AIFunction function, AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(arguments);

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
        if (_allowedTools is not null && !requestInput && !_allowedTools.Contains(function.Name))
        {
            return $"tool call blocked: tool '{function.Name}' is not allowed by the agent type";
        }

        var mode = _mode;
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

    /// <summary>
    ///     The plan this call writes: the project-relative path (<c>/</c> separators) of its last path argument when the
    ///     mode is plan, the tool's access is <c>write</c>, it is not <c>Delete</c> and every path argument is inside
    ///     <see cref="PlanScope" />; otherwise null.
    /// </summary>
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

    /// <summary>
    ///     The path relative to the project root with <c>/</c> separators, or null when it is empty, invalid or outside the root.
    /// </summary>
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

    /// <summary>
    ///     Converts a root-relative glob to an anchored regex: <c>**</c> matches any segments, <c>*</c> any characters
    ///     within a segment, <c>?</c> one character within a segment.
    /// </summary>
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
                    // "**/" matches zero or more whole segments.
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

    /// <summary>Whether <paramref name="glob" /> has <paramref name="c" /> at <paramref name="index" />.</summary>
    private static bool IsAt(string glob, int index, char c)
    {
        return index < glob.Length && glob[index] == c;
    }

    /// <summary>The pattern for one glob character within a segment: <c>*</c>, <c>?</c> or a literal.</summary>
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
