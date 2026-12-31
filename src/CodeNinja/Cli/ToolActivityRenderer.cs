using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public sealed class ToolActivityRenderer
{
    private const int _MaxDiffLines = 16;

    private const string _Indent = "  ";

    // Status lines and tool output share a lock so concurrent calls and sub-agents can't interleave a block.
    private readonly Lock _lock = new();
    private readonly string _projectRoot;

    private readonly ITerminal _terminal;

    // An intervening write invalidates both keys: otherwise an outcome could appear under the wrong call
    // or a progress update could overwrite another agent's line.
    private object? _lastCall;

    private object? _lastProgress;

    public ToolActivityRenderer(ITerminal terminal, string projectRoot)
    {
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.GetFullPath(projectRoot);
    }

    public void Started(ToolCallStarted call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var line = FormatCall(call.Function.Name, call.Arguments, _terminal.Width);
        lock (_lock)
        {
            _terminal.WriteToolActivity(line + "\n");
            _lastCall = call.Context;
            _lastProgress = null;
        }
    }

    public void Completed(ToolCallCompleted call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var width = _terminal.Width;
        var body = new StringBuilder();
        if (OutcomeText(call) is { } outcome)
        {
            body.Append(FormatOutcomeLine(call.Outcome, outcome, width)).Append('\n');
        }

        if (call.Change is { } change)
        {
            AppendDiff(body, UnifiedDiff.Lines(change.Before, change.After), _terminal.UseColor);
        }

        if (call.Started && body.Length == 0)
        {
            return;
        }

        var line = FormatCall(call.Function.Name, call.Arguments, width);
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

    public void WriteStatus(string line, object? progressKey = null)
    {
        if (progressKey != null && _terminal.CanReplaceErrorLine)
        {
            line = Fit(line, _terminal.Width);
        }

        if (_terminal.UseErrorColor)
        {
            line = TerminalStyle.StyleStatusLine(line);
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

    // A wrapped progress line would leave stale rows when replaced.
    public void WriteProgress(object key, string line)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (!_terminal.CanReplaceErrorLine)
        {
            return;
        }

        line = Fit(line, _terminal.Width);
        if (_terminal.UseErrorColor)
        {
            line = TerminalStyle.StyleStatusLine(line);
        }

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

    // Strip untrusted escapes before adding color so tool names can't inject ANSI or distort the measured width.
    private string FormatCall(string name, AIFunctionArguments arguments, int width)
    {
        if (Shells.IsTool(name))
        {
            return FormatShellCall(name, ToolArgs.GetString(arguments, "command") ?? string.Empty);
        }

        var fitted = Fit(CallLine(name, arguments), width);
        if (!_terminal.UseColor)
        {
            return fitted;
        }

        var safeName = DisplayText.Safe(name);
        if (fitted.Length <= safeName.Length || !fitted.StartsWith(safeName, StringComparison.Ordinal))
        {
            return TerminalStyle.ToolName(fitted);
        }

        return TerminalStyle.ToolName(safeName) + fitted[safeName.Length..];
    }

    // Leave wrapping to the terminal so long lines also stay intact in redirected output.
    // Only built-in shell names reach here. Sanitize each command line before indenting continuations.
    private string FormatShellCall(string name, string command)
    {
        var text = new StringBuilder(_terminal.UseColor ? TerminalStyle.ToolName(name) : name);
        using var lines = new StringReader(command);
        var first = true;
        while (lines.ReadLine() is { } line)
        {
            if (!first)
            {
                text.Append('\n');
            }

            if (line.Length > 0)
            {
                text.Append(first ? " " : _Indent);
                text.Append(line.Contains('\t') ? string.Join('\t', line.Split('\t').Select(DisplayText.Safe)) : DisplayText.Safe(line));
            }

            first = false;
        }

        return text.ToString();
    }

    private string FormatOutcomeLine(ToolCallOutcome outcome, string text, int width)
    {
        var fitted = Fit(_Indent + text, width);
        if (!_terminal.UseColor || outcome == ToolCallOutcome.Succeeded)
        {
            return fitted;
        }

        var code = outcome == ToolCallOutcome.Failed ? TerminalStyle.Red : TerminalStyle.Yellow;
        return fitted.StartsWith(_Indent, StringComparison.Ordinal) && fitted.Length > _Indent.Length
            ? _Indent + TerminalStyle.Wrap(fitted[_Indent.Length..], code)
            : TerminalStyle.Wrap(fitted, code);
    }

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
            SkillActivation.Name => ToolArgs.GetString(arguments, "name"),
            "Agent" => ToolArgs.GetString(arguments, "description"),
            "Verify" => VerifyArgument(arguments),
            ChatTools.PostName => ChatPostArgument(arguments),
            ChatTools.ReadName => ChatReadArgument(arguments),
            RequestInputTool.Name => FirstLine(ToolArgs.GetString(arguments, "question")?.TrimStart()),

            _ => FirstArgument(arguments)
        };
    }

    private static string VerifyArgument(AIFunctionArguments arguments)
    {
        var action = ToolArgs.GetString(arguments, "action");
        if (action is not ("build" or "test")) return "[invalid action]";
        if (arguments.TryGetValue("filters", out var value) && ToolArgs.TryGetStringArray(value, out var filters))
        {
            action += " filters=" + filters.Length.ToString(CultureInfo.InvariantCulture);
        }

        return ToolArgs.GetBool(arguments, "follow_edits") == true ? action + " follow_edits=true" : action;
    }

    private static string ChatReadArgument(AIFunctionArguments arguments)
    {
        if (ToolArgs.GetString(arguments, "issue_id") is { } id) return "issue_id " + id;
        var filter = ToolArgs.GetBool(arguments, "requests_only") == true ? "requests_only=true " : "";
        if (ToolArgs.GetString(arguments, "issues") is { } issues) filter += $"issues={issues} ";
        return ToolArgs.GetInt(arguments, "claims_offset") is { } offset
            ? filter + "claims_offset " + offset.ToString(CultureInfo.InvariantCulture)
            : filter + "after_id " + (ToolArgs.GetString(arguments, "after_id") ?? "0");
    }

    private static string ChatPostArgument(AIFunctionArguments arguments)
    {
        if (ChatTools.IsFileAction(arguments))
        {
            var action = ToolArgs.GetString(arguments, "file_action") ?? "[missing file_action]";
            var path = ToolArgs.GetString(arguments, "path");
            var file = string.IsNullOrEmpty(path) ? action : $"{action} {path}";
            var target = ToolArgs.GetString(arguments, "to") is { Length: > 0 } to ? $" to {to}" : "";
            return $"[no message] {file}{target}";
        }

        var parts = new List<string>();
        if (ToolArgs.GetString(arguments, "issue_action") is { } actionName)
        {
            var id = ToolArgs.GetString(arguments, "issue_id") is { } number ? $" #{number}" : "";
            parts.Add($"[issue{id} {actionName}]");
            if (ToolArgs.GetString(arguments, "assignee") is { } assignee) parts.Add("assignee=" + assignee);
        }

        if (ToolArgs.GetString(arguments, "integration") is { } result)
        {
            parts.Add("integration=" + result);
        }

        if (arguments.TryGetValue("mentions", out var value) && ToolArgs.TryGetStringArray(value, out var items))
        {
            parts.AddRange(items.Select(item => "@" + item.TrimStart('@')));
        }

        var text = FirstLine(ToolArgs.GetString(arguments, "text")?.TrimStart());
        parts.Add(string.IsNullOrEmpty(text) ? "[empty text]" : text);

        return string.Join(' ', parts).Trim();
    }

    private string LspArgument(AIFunctionArguments arguments)
    {
        var line = ToolArgs.GetInt(arguments, "line");
        var path = RelativePath(ToolArgs.GetString(arguments, "file_path"));

        return $"{ToolArgs.GetString(arguments, "operation")} {path}{(line is { } l ? $":{l}" : "")}".Trim();
    }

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
                    return MeaiJson.ToRecordedJsonString(value);
            }
        }

        return null;
    }

    private static string? OutcomeText(ToolCallCompleted call)
    {
        return call.Outcome switch
        {
            // Show the stored message ID, never the hook context or chat delivery appended to the receipt.
            ToolCallOutcome.Succeeded when call.Function.Name == ChatTools.PostName && !ChatTools.IsFileAction(call.Arguments) => FirstLine(call.Result),
            ToolCallOutcome.Succeeded when call.Function.Name == "Verify" => FirstLine(call.Result),
            ToolCallOutcome.Failed => FirstLine(call.Result),
            ToolCallOutcome.BlockedByGate => "blocked by mode gate: " + FirstLine((call.Reason ?? call.Result).TrimStart()),
            ToolCallOutcome.BlockedByHook => "blocked by hook: " + FirstLine((call.Reason ?? call.Result).TrimStart()),
            ToolCallOutcome.StoppedRepeated => "stopped: " + FirstLine((call.Reason ?? call.Result).TrimStart()),
            _ => null
        };
    }

    private static void AppendDiff(StringBuilder body, IReadOnlyList<string> lines, bool useColor)
    {
        var shown = Math.Min(lines.Count, _MaxDiffLines);
        for (var i = 0; i < shown; i++)
        {
            var diffLine = useColor ? TerminalStyle.StyleDiffLine(lines[i]) : lines[i];
            body.Append(_Indent).Append(diffLine).Append('\n');
        }

        var more = lines.Count - shown;
        if (more > 0)
        {
            var note = string.Create(CultureInfo.InvariantCulture, $"… {more} {(more == 1 ? "more line" : "more lines")}");
            body.Append(_Indent).Append(useColor ? TerminalStyle.GrayText(note) : note).Append('\n');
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

    // A wide grapheme may leave a column unused. Splitting it would corrupt the displayed text.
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
