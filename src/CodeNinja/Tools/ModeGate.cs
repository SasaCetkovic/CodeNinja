using System.Text;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
/// The mode gate (AD-7): decides each tool call from (mode, writeScope) using <c>cn.access</c>/<c>cn.pathArgs</c>.
/// <c>read</c> is allowed in every mode except that children cannot invoke <c>Agent</c>; <c>write</c> needs every path argument inside the mode's write scope (ask has
/// none, plan has <c>.agents/plans/**</c>, edit has <c>**</c> unless a scope is passed to the constructor). Supplied and inherited scopes also restrict plan writes; <c>exec</c> (including a
/// tool without <c>cn.access</c>, or a <c>write</c> tool without <c>cn.pathArgs</c>) is allowed in edit only, except that
/// ask/plan allow a read-only <c>Bash</c> or <c>PowerShell</c> command. Not a security boundary: writes made through a
/// shell tool are not enforced.
/// </summary>
public sealed class ModeGate
{
    public static readonly IReadOnlyList<string> PlanScope = [".agents/plans/**"];
    public static readonly IReadOnlyList<string> DefaultEditScope = ["**"];

    private readonly string _projectRoot;
    private readonly IReadOnlyList<string> _readOnlyPrefixes;
    private readonly IReadOnlyList<string> _powerShellReadOnlyPrefixes;
    private readonly IReadOnlyList<Regex> _planScope;
    private readonly IReadOnlyList<Regex> _editScope;
    private readonly IReadOnlyList<IReadOnlyList<Regex>> _inheritedScopes;
    public int DelegationDepth { get; }
    public IReadOnlyList<IReadOnlyList<string>> WriteScopes { get; }
    private readonly HashSet<string>? _allowedTools;
    private volatile AgentMode _mode = AgentMode.Ask;

    public ModeGate(string projectRoot, IEnumerable<string>? readOnlyPrefixes = null, IEnumerable<string>? editScope = null,
        int delegationDepth = 0, IEnumerable<IEnumerable<string>>? inheritedScopes = null,
        IEnumerable<string>? allowedTools = null, IEnumerable<string>? powerShellReadOnlyPrefixes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        _readOnlyPrefixes = (readOnlyPrefixes ?? BashToolSettings.DefaultReadOnlyPrefixes).ToList();
        _powerShellReadOnlyPrefixes = (powerShellReadOnlyPrefixes ?? PowerShellToolSettings.DefaultReadOnlyPrefixes).ToList();
        _planScope = PlanScope.Select(GlobToRegex).ToList();
        var ownScope = (editScope ?? DefaultEditScope).ToArray();
        _editScope = ownScope.Select(GlobToRegex).ToList();
        WriteScopes = new[] { (IReadOnlyList<string>)ownScope }
            .Concat((inheritedScopes ?? []).Select(s => (IReadOnlyList<string>)s.ToArray())).ToArray();
        _inheritedScopes = WriteScopes.Select(s => (IReadOnlyList<Regex>)s.Select(GlobToRegex).ToArray()).ToArray();
        DelegationDepth = delegationDepth;
        _allowedTools = allowedTools is null ? null : new HashSet<string>(allowedTools, StringComparer.Ordinal);
    }

    /// <summary>
    /// The mode calls are gated by. The REPL sets it only between turns, so a turn is never gated by two modes.
    /// </summary>
    public AgentMode Mode
    {
        get => _mode;
        set => _mode = value;
    }

    /// <summary>The <c>Bash</c> read-only prefixes.</summary>
    public IReadOnlyList<string> ReadOnlyPrefixes => _readOnlyPrefixes;

    /// <summary>The <c>PowerShell</c> read-only prefixes.</summary>
    public IReadOnlyList<string> PowerShellReadOnlyPrefixes => _powerShellReadOnlyPrefixes;

    /// <summary>
    /// The normalized project root (no trailing separator) that write scopes are relative to.
    /// </summary>
    public string ProjectRoot => _projectRoot;

    /// <summary>
    /// Decides one call; re-callable (Epic 3 re-runs it after a hook rewrites the input).
    /// Returns null when the call may run, otherwise a one-line <c>tool call blocked:</c> or <c>error:</c> result.
    /// </summary>
    public string? Check(AIFunction function, AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(arguments);

        if (function.Name == "Agent" && DelegationDepth >= 1)
        {
            return "tool call blocked: sub-agents cannot delegate below depth one";
        }

        if (_allowedTools is not null && !_allowedTools.Contains(function.Name))
            return $"tool call blocked: tool '{function.Name}' is not allowed by the agent type";

        AgentMode mode = _mode;
        string access = ToolFunction.ToolAccess(function);
        if (access == "read")
        {
            return null;
        }

        var pathArgs = PathArgs(function);
        if (access == "write" && pathArgs.Count > 0)
        {
            return CheckWrite(mode, pathArgs, arguments);
        }

        return CheckExec(mode, function, arguments);
    }

    /// <summary>
    /// The plan this call writes (FR17): the project-relative path (<c>/</c> separators) of its last path argument when the
    /// mode is plan, the tool's access is <c>write</c>, it is not <c>Delete</c> and every path argument is inside
    /// <see cref="PlanScope"/>; otherwise null.
    /// </summary>
    public string? PlanWritePath(AIFunction function, AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(arguments);

        if (_mode != AgentMode.Plan || ToolFunction.ToolAccess(function) != "write" || function.Name == DeleteTool.Name)
        {
            return null;
        }

        var pathArgs = PathArgs(function);
        string? last = null;
        foreach (string argName in pathArgs)
        {
            string? relative = RelativeToRoot(ToolArgs.GetString(arguments, argName));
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
            return BashReadOnlyCheck.IsReadOnly(ToolArgs.GetString(arguments, "command"), _readOnlyPrefixes)
                ? null
                : $"tool call blocked: not available in {mode.ToWire()} mode: Bash runs only read-only commands starting with one of: " +
                  $"{string.Join(", ", _readOnlyPrefixes)} (without $(, backticks, or unquoted ; | & > < or newlines)";
        }

        if (string.Equals(function.Name, PowerShellTool.Name, StringComparison.Ordinal))
        {
            return PowerShellReadOnlyCheck.IsReadOnly(ToolArgs.GetString(arguments, "command"), _powerShellReadOnlyPrefixes)
                ? null
                : $"tool call blocked: not available in {mode.ToWire()} mode: PowerShell runs only read-only commands starting with one of: " +
                  $"{string.Join(", ", _powerShellReadOnlyPrefixes)} (without $ outside single quotes, backticks, curly quotes, " +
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
        foreach (string argName in pathArgs)
        {
            string? value = ToolArgs.GetString(arguments, argName);
            if (!InScope(value, scope) || !_inheritedScopes.All(inherited => InScope(value, inherited)))
            {
                return mode == AgentMode.Plan
                    ? "tool call blocked: not available in plan mode"
                    : $"error: {Describe(value, argName)} is outside the write scope";
            }
        }

        return null;
    }

    private static string Describe(string? value, string argName) =>
        string.IsNullOrEmpty(value) ? $"(empty {argName})" : OneLine(value);

    private bool InScope(string? value, IReadOnlyList<Regex> scope)
    {
        string? relative = RelativeToRoot(value);
        return relative != null && scope.Any(glob => glob.IsMatch(relative));
    }

    /// <summary>
    /// The path relative to the project root with <c>/</c> separators, or null when it is empty, invalid or outside the root.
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
            full = Path.GetFullPath(value, _projectRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        string relative = Path.GetRelativePath(_projectRoot, full);
        if (relative == ".")
        {
            return string.Empty;
        }
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith("../", StringComparison.Ordinal))
        {
            return null;
        }

        return relative.Replace(Path.DirectorySeparatorChar, '/');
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
    /// Converts a root-relative glob to an anchored regex: <c>**</c> matches any segments, <c>*</c> any characters
    /// within a segment, <c>?</c> one character within a segment.
    /// </summary>
    public static Regex GlobToRegex(string glob)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(glob);
        var pattern = new StringBuilder("^");
        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                i++;
                if (i + 1 < glob.Length && glob[i + 1] == '/')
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
            else if (c == '*')
            {
                pattern.Append("[^/]*");
            }
            else if (c == '?')
            {
                pattern.Append("[^/]");
            }
            else
            {
                pattern.Append(Regex.Escape(c.ToString()));
            }
        }
        pattern.Append('$');
        return new Regex(pattern.ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
