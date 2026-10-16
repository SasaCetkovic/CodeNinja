using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     Shows the main session's tool calls as they run (FR21): one line per call,
///     <c>
///         &lt;tool name&gt; &lt;main
///         argument&gt;
///     </c>
///     , written when the call is about to run; a two-space-indented outcome line for a failure or a block;
///     and a capped unified diff for a successful <c>Write</c>, <c>Edit</c> or <c>Delete</c>. Display-only: nothing it writes reaches the
///     transcript (NFR18).
/// </summary>
/// <remarks>
///     Every write is one whole block under one lock that stderr status lines written while calls run (<see cref="WriteStatus" />:
///     sub-agent status lines, a <c>Skill</c> warning; <see cref="WriteProgress" />: a sub-agent's running tool-call count)
///     also take, so concurrent calls and children never mix mid-line. When another line was written after a call's line, the call's line
///     is written again before its outcome or diff, so each sits under its own call. Call and outcome lines pass through
///     <see cref="DisplayText.Safe" /> and are cut to <see cref="ITerminal.Width" /> columns (<see cref="DisplayWidth" />: a
///     wide character counts two, a combining mark none); diff lines are not cut. A change over the
///     <see cref="UnifiedDiff" /> budget (<see cref="UnifiedDiff._MaxInputLines" />, <see cref="UnifiedDiff._MaxInputChars" />)
///     prints no diff and no note, the same as a change that could not be read, so a started call without an outcome line
///     writes nothing more.
/// </remarks>
public sealed class ToolActivityRenderer
{
    /// <summary>The most diff lines shown for one call; the rest are counted in a <c>… N more lines</c> line.</summary>
    private const int _MaxDiffLines = 16;

    private const string _Indent = "  ";

    // AIJsonUtilities.DefaultOptions indents; an argument shown on one line needs compact JSON.
    private static readonly JsonSerializerOptions _compactJson = new(AIJsonUtilities.DefaultOptions) { WriteIndented = false };
    private readonly Lock _lock = new();
    private readonly string _projectRoot;

    private readonly ITerminal _terminal;

    // The call whose line is the last line written; null after any other line.
    private object? _lastCall;

    // The key of the progress line (WriteProgress) that is the last line written; null after any other line.
    private object? _lastProgress;

    /// <param name="projectRoot">The root that <c>Read</c>/<c>Write</c>/<c>Edit</c>/<c>Delete</c>/<c>Symbols</c> paths are shown relative to.</param>
    public ToolActivityRenderer(ITerminal terminal, string projectRoot)
    {
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.GetFullPath(projectRoot);
    }

    /// <summary>
    ///     Writes the line of a call that is about to run.
    /// </summary>
    public void Started(ToolCallStarted call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var line = Fit(CallLine(call.Function.Name, call.Arguments), _terminal.Width);
        lock (_lock)
        {
            _terminal.WriteToolActivity(line + "\n");
            _lastCall = call.Context;
            _lastProgress = null;
        }
    }

    /// <summary>
    ///     Writes a finished call's outcome and diff, if any, under its line; a call that never started gets its line here.
    /// </summary>
    public void Completed(ToolCallCompleted call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var width = _terminal.Width;
        var body = new StringBuilder();
        if (OutcomeText(call) is { } outcome)
        {
            body.Append(Fit(_Indent + outcome, width)).Append('\n');
        }

        if (call.Change is { } change)
        {
            AppendDiff(body, UnifiedDiff.Lines(change.Before, change.After));
        }

        if (call.Started && body.Length == 0)
        {
            return;
        }

        var line = Fit(CallLine(call.Function.Name, call.Arguments), width);
        lock (_lock)
        {
            var block = !call.Started || !ReferenceEquals(_lastCall, call.Context)
                ? line + "\n" + body
                : body.ToString();

            _terminal.WriteToolActivity(block);
            _lastCall = call.Context;
            _lastProgress = null;
        }
    }

    /// <summary>
    ///     Writes one whole line to stderr under the same lock, for any line that can be written while calls run (a sub-agent
    ///     <c>Agent &lt;id&gt;:</c> status line, a <c>Skill</c> warning); the next outcome or diff repeats its call's line. The
    ///     text is written as given, and a write exception propagates to the caller.
    /// </summary>
    /// <param name="progressKey">
    ///     For the line that ends a progress line's run (a sub-agent's finish line): when that
    ///     key's <see cref="WriteProgress" /> line is the last line written and the terminal can rewrite it, this line
    ///     replaces it. On a terminal that can rewrite lines, a line with a key is cut to the terminal width.
    /// </param>
    public void WriteStatus(string line, object? progressKey = null)
    {
        if (progressKey != null && _terminal.CanReplaceErrorLine)
        {
            line = Fit(line, _terminal.Width);
        }

        lock (_lock)
        {
            var replace = progressKey != null && ReferenceEquals(_lastProgress, progressKey) && _terminal.CanReplaceErrorLine;
            _lastCall = null;
            _lastProgress = null;
            if (replace)
            {
                _terminal.ReplaceErrorLine(line);
            }
            else
            {
                _terminal.WriteError(line);
            }
        }
    }

    /// <summary>
    ///     Writes a line that the next progress line with the same <paramref name="key" /> rewrites in place (a sub-agent's
    ///     running tool-call count), under the same lock as <see cref="WriteStatus" />. The line is rewritten only while it is
    ///     the last line written; after any other line the next one is a new line. On a terminal that cannot rewrite a line
    ///     (<see cref="ITerminal.CanReplaceErrorLine" /> false) nothing is written. The line is cut to the terminal width, so
    ///     a rewrite never wraps; a write exception propagates to the caller.
    /// </summary>
    public void WriteProgress(object key, string line)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (!_terminal.CanReplaceErrorLine)
        {
            return;
        }

        line = Fit(line, _terminal.Width);
        lock (_lock)
        {
            var replace = ReferenceEquals(_lastProgress, key);
            _lastCall = null;
            _lastProgress = null;
            if (replace)
            {
                _terminal.ReplaceErrorLine(line);
            }
            else
            {
                _terminal.WriteError(line);
            }

            _lastProgress = key;
        }
    }

    /// <summary>
    ///     <c>&lt;tool name&gt; &lt;main argument&gt;</c>, or the tool name alone when there is no main argument; not yet
    ///     made safe or cut.
    /// </summary>
    private string CallLine(string name, AIFunctionArguments arguments)
    {
        var main = MainArgument(name, arguments);

        return string.IsNullOrEmpty(main) ? name : name + " " + main;
    }

    private string? MainArgument(string name, AIFunctionArguments arguments)
    {
        return name switch
        {
            ReadTool.Name or WriteTool.Name or EditTool.Name or DeleteTool.Name => RelativePath(ToolArgs.GetString(arguments, "file_path")),
            SymbolsTool.Name => arguments.ContainsKey("file_path")
                ? RelativePath(ToolArgs.GetString(arguments, "file_path"))
                : ToolArgs.GetString(arguments, "name"),
            LspTool.Name => LspArgument(arguments),
            GrepTool.Name or GlobTool.Name => ToolArgs.GetString(arguments, "pattern"),
            SearchTool.Name => ToolArgs.GetString(arguments, "query"),
            BashTool.Name or PowerShellTool.Name => FirstLine(ToolArgs.GetString(arguments, "command")?.TrimStart()),
            SkillActivation.Name => ToolArgs.GetString(arguments, "name"),
            "Agent" => ToolArgs.GetString(arguments, "description"),

            // MCP tools (mcp__…) and any other tool, such as InvalidToolCall.
            _ => FirstArgument(arguments)
        };
    }

    /// <summary><c>&lt;operation&gt; &lt;relative path&gt;[:&lt;line&gt;]</c>, for example <c>findReferences src/greet.go:4</c>.</summary>
    private string LspArgument(AIFunctionArguments arguments)
    {
        var line = ToolArgs.GetInt(arguments, "line");
        var path = RelativePath(ToolArgs.GetString(arguments, "file_path"));

        return $"{ToolArgs.GetString(arguments, "operation")} {path}{(line is { } l ? $":{l}" : "")}".Trim();
    }

    /// <summary>
    ///     The path relative to the project root with <c>/</c> separators; as given when it is outside the root or cannot
    ///     be resolved.
    /// </summary>
    private string? RelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                return path;
            }

            var relative = Path.GetRelativePath(_projectRoot, Path.GetFullPath(path));
            var outside = Path.IsPathRooted(relative) ||
                          (relative.StartsWith("..", StringComparison.Ordinal) &&
                           (relative.Length == 2 || relative[2] == Path.DirectorySeparatorChar || relative[2] == Path.AltDirectorySeparatorChar));

            if (outside)
            {
                return path;
            }

            return Path.DirectorySeparatorChar == '/' ? relative : relative.Replace(Path.DirectorySeparatorChar, '/');
        }
        catch
        {
            return path;
        }
    }

    /// <summary>
    ///     The first argument in the order the model sent them: a string as its text, any other value as compact JSON.
    /// </summary>
    private static string? FirstArgument(AIFunctionArguments arguments)
    {
        foreach (var (_, value) in arguments)
        {
            switch (value)
            {
                case string text:
                    return text;
                case JsonElement { ValueKind: JsonValueKind.String } element:
                    return element.GetString();
                case null:
                    return "null";
                default:
                    try
                    {
                        return JsonSerializer.Serialize(value, _compactJson);
                    }
                    catch
                    {
                        return Convert.ToString(value, CultureInfo.InvariantCulture);
                    }
            }
        }

        return null;
    }

    private static string? OutcomeText(ToolCallCompleted call)
    {
        return call.Outcome switch
        {
            ToolCallOutcome.Failed => FirstLine(call.Result),
            ToolCallOutcome.BlockedByGate => "blocked by mode gate: " + FirstLine((call.Reason ?? call.Result).TrimStart()),
            ToolCallOutcome.BlockedByHook => "blocked by hook: " + FirstLine((call.Reason ?? call.Result).TrimStart()),
            ToolCallOutcome.StoppedRepeated => "stopped: " + FirstLine((call.Reason ?? call.Result).TrimStart()),
            _ => null
        };
    }

    private static void AppendDiff(StringBuilder body, IReadOnlyList<string> lines)
    {
        var shown = Math.Min(lines.Count, _MaxDiffLines);
        for (var i = 0; i < shown; i++)
        {
            body.Append(_Indent).Append(lines[i]).Append('\n');
        }

        var more = lines.Count - shown;
        if (more > 0)
        {
            body.Append(_Indent).Append("… ").Append(more.ToString(CultureInfo.InvariantCulture))
                .Append(more == 1 ? " more line" : " more lines").Append('\n');
        }
    }

    private static string? FirstLine(string? text)
    {
        if (text == null)
        {
            return null;
        }

        var end = text.AsSpan().IndexOfAny('\r', '\n');

        return end < 0 ? text : text[..end];
    }

    /// <summary>
    ///     Makes a line safe to show and cuts it to <paramref name="width" /> terminal columns, as
    ///     <see cref="DisplayWidth" /> counts them (a wide character takes two, a combining mark none): a wider line keeps
    ///     the whole grapheme clusters that fit in <c>width - 1</c> columns and ends with <c>…</c>. A cluster that
    ///     does not fit is left out, so the result can be narrower than <paramref name="width" />.
    /// </summary>
    internal static string Fit(string line, int width)
    {
        var safe = DisplayText.Safe(line);
        if (width <= 0)
        {
            width = TerminalWidth.Default;
        }

        if (DisplayWidth.Of(safe) <= width)
        {
            return safe;
        }

        return safe[..DisplayWidth.PrefixLength(safe, width - 1)] + "…";
    }
}

/// <summary>
///     Whether the process's stderr is a terminal a line can be rewritten on: not redirected, and <c>TERM</c> set and not
///     <c>dumb</c>; and the sequence that moves to the start of the last line and clears it.
/// </summary>
public static class ErrorLineRewritable
{
    /// <summary><c>ESC[1A</c> <c>\r</c> <c>ESC[2K</c>: up one line, to its start, and clear it.</summary>
    public const string Replace = "\u001b[1A\r\u001b[2K";

    private static readonly Lazy<bool> _rewritable = new(() =>
    {
        try
        {
            return Evaluate(Console.IsErrorRedirected, Environment.GetEnvironmentVariable("TERM"));
        }
        catch
        {
            return false;
        }
    });

    /// <summary>The process's stderr, evaluated once.</summary>
    public static bool Value => _rewritable.Value;

    /// <summary>
    ///     False when stderr is redirected, or when <paramref name="term" /> is unset, empty or <c>dumb</c> (an unknown
    ///     terminal may print the escape sequence instead of acting on it).
    /// </summary>
    private static bool Evaluate(bool errorRedirected, string? term)
    {
        return !errorRedirected && !string.IsNullOrEmpty(term) && !string.Equals(term, "dumb", StringComparison.Ordinal);
    }
}

/// <summary>
///     The tool activity width of a terminal: an injected width, else <see cref="Console.WindowWidth" /> on a real console,
///     else <see cref="Default" />.
/// </summary>
internal static class TerminalWidth
{
    public const int Default = 80;

    public static int Resolve(int? injected, bool realConsole)
    {
        if (injected is > 0)
        {
            return injected.Value;
        }

        if (realConsole)
        {
            try
            {
                var width = Console.WindowWidth;

                if (width > 0)
                {
                    return width;
                }
            }
            catch
            {
                // No terminal to measure (for example, a redirected stream).
            }
        }

        return Default;
    }
}