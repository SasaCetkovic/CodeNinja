using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

public sealed record HandoffCommand(string Command, string Outcome, string Output);

public sealed record HandoffFacts(string OriginalTask, IReadOnlyList<HandoffCommand> Commands, HandoffCommand? LatestTest, string? ActivePlan);

public static partial class Handoff
{
    public const string Folder = ".agents/handoffs";

    private const int _TailLines = 40;

    private const int _TailChars = 4000;

    private const int _MaxSlugLength = 40;

    private const string _OriginalTaskHeading = "## Original task";
    private const string _FilesChangedHeading = "## Files changed";
    private const string _CommandsRunHeading = "## Commands run";
    private const string _LatestTestHeading = "## Latest test output";
    private const string _ActivePlanHeading = "## Active plan";
    private const string _NotesHeading = "## Notes";

    public const string NotesPrompt =
        "Write handoff notes for a fresh session that continues this work without this conversation. The harness " +
        "already records the original task, the files changed, the commands run with their exit codes, the latest test " +
        "output and the active plan, so do not repeat them. Do not call any tools. Answer in Markdown with exactly these " +
        "three sections, and nothing before or after them:\n\n" +
        "### Decisions\nWhat was decided, and why.\n\n" +
        "### Dead ends\nWhat was tried and did not work, and why.\n\n" +
        "### Next steps\nWhat remains to be done, in order.\n\n" +
        "Be brief and specific: name files, functions and commands.";

    public const string ContinuePrompt =
        "Continue the task from the handoff above. Do not repeat completed commands or edits. " +
        "Check the current state if uncertain. When the task is done, give your final answer.";

    public const string NotesTooFull = "the context is too full for the model to write them";

    private const string _ContextOpen = "<cn-context";
    private const string _ContextClose = "</cn-context>";
    private const string _HandoffBlockOpen = "<cn-context kind=\"handoff\">";

    [GeneratedRegex(@"^exit code: (-?\d+)\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ExitCodeLine();

    [GeneratedRegex(@"^\[output truncated: showing (?:first \d+ and last \d+|last \d+|\d+) of \d+ characters; full output saved to (.+)\]\r?$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex TruncationMarker();

    [GeneratedRegex(@"<\\(/?)(cn-context)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EscapedContextTag();

    [GeneratedRegex("[a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordRun();

    public static HandoffFacts ExtractFacts(IReadOnlyList<ChatMessage> transcript, string projectRoot, IReadOnlyList<string> testCommands, Func<string, string?> readSpill)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(testCommands);
        ArgumentNullException.ThrowIfNull(readSpill);

        var results = ResultTexts(transcript);
        var collector = new CallFacts(projectRoot, testCommands, readSpill);
        foreach (var message in transcript.Where(m => m.Role == ChatRole.Assistant))
        {
            foreach (var call in message.Contents.OfType<FunctionCallContent>())
            {
                collector.Add(call, results.GetValueOrDefault(call.CallId) ?? string.Empty);
            }
        }

        var first = transcript.FirstOrDefault(m => m.Role == ChatRole.User);

        return new HandoffFacts(first is null ? string.Empty : OriginalTask(first.Text), collector.Commands, collector.LatestTest, collector.ActivePlan);
    }

    // A resumed session's first prompt can be unrelated to the request that overflowed. Preserve the latest
    // operator prompt and its delivered steers in the task section, which survives a second handoff. Never
    // use a hook/goal continuation, a notes request, a tool result or a provider error as user instructions.
    internal static HandoffFacts WithLatestInstructions(HandoffFacts facts, IReadOnlyList<ChatMessage> transcript)
    {
        var latest = new List<string>();
        foreach (var message in transcript)
        {
            if (message.Role == ChatRole.User && PromptProvenance.TryGetEditorInput(message, out var input) && input != null)
            {
                latest.Clear();
                if (input.Trim() != facts.OriginalTask)
                {
                    latest.Add(input);
                }
            }

            latest.AddRange(PromptProvenance.GetSteers(message));
        }

        return latest.Count == 0 ? facts : facts with
        {
            OriginalTask = facts.OriginalTask + "\n\nLatest user instructions:\n\n" + string.Join("\n\n", latest)
        };
    }

    private static Dictionary<string, string> ResultTexts(IReadOnlyList<ChatMessage> transcript)
    {
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in transcript.Where(m => m.Role == ChatRole.Tool))
        {
            foreach (var result in message.Contents.OfType<FunctionResultContent>())
            {
                results[result.CallId] = ProtocolClientSupport.ToolResultText(result);
            }
        }

        return results;
    }

    /// <summary>Prefer the previous handoff's task so a chain of handoffs keeps the first task.</summary>
    private static string OriginalTask(string userText)
    {
        ArgumentNullException.ThrowIfNull(userText);
        var rest = userText;
        string? chained = null;
        while (rest.StartsWith(_ContextOpen, StringComparison.Ordinal))
        {
            var close = rest.IndexOf(_ContextClose, StringComparison.Ordinal);

            if (close < 0)
            {
                break;
            }

            var block = rest[..close];
            if (chained == null && block.StartsWith(_HandoffBlockOpen, StringComparison.Ordinal))
            {
                chained = OriginalTaskSection(block[_HandoffBlockOpen.Length..]);
            }

            rest = rest[(close + _ContextClose.Length)..];
            if (rest.StartsWith('\n'))
            {
                rest = rest[1..];
            }
        }

        if (chained == null)
        {
            return rest.Trim();
        }

        // Render writes None. for an empty task.
        return chained == "None." ? string.Empty : Unescape(chained);
    }

    /// <summary>Only the Files changed heading ends the task because the task itself may contain headings.</summary>
    private static string? OriginalTaskSection(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, line => line.TrimEnd() == _OriginalTaskHeading);

        if (start < 0)
        {
            return null;
        }

        var end = Array.FindIndex(lines, start + 1, line => line.TrimEnd() == _FilesChangedHeading);

        return string.Join('\n', lines[(start + 1)..(end < 0 ? lines.Length : end)]).Trim();
    }

    private static string Unescape(string text)
    {
        return EscapedContextTag().Replace(text, m => "<" + m.Groups[1].Value + m.Groups[2].Value);
    }

    private static bool MatchesTestCommand(string command, string entry)
    {
        ArgumentNullException.ThrowIfNull(command);
        entry = entry?.Trim() ?? string.Empty;

        if (entry.Length == 0)
        {
            return false;
        }

        for (var index = command.IndexOf(entry, StringComparison.Ordinal);
             index >= 0;
             index = command.IndexOf(entry, index + 1, StringComparison.Ordinal))
        {
            var after = index + entry.Length;

            if ((index == 0 || IsBoundary(command[index - 1])) && (after == command.Length || IsBoundary(command[after])))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBoundary(char c)
    {
        return char.IsWhiteSpace(c) || c is ';' or '&' or '|' or '(' or ')' or '{' or '}';
    }

    // A Verify test request may stop at admission or build. Only an attempted test has a T receipt.
    [GeneratedRegex(@"^(?:passed|error: (?:failed|inconclusive)) T[0-9]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex TestReceipt();

    private static HandoffCommand Command(string command, string result, Func<string, string?> readSpill, bool shell = true)
    {
        var text = result;
        if (TruncationMarker().Matches(result) is { Count: > 0 } markers)
        {
            var marker = markers[^1];
            if (readSpill(marker.Groups[1].Value) is { } spilled)
            {
                text = spilled;
            }
            else if (marker.Value.Contains("last ", StringComparison.Ordinal))
            {
                // Head+tail or tail truncation: drop only the marker line so the trailing exit code and failure lines
                // survive when the spill file can no longer be read.
                var before = result[..marker.Index].TrimEnd('\n');
                var after = result[(marker.Index + marker.Length)..].TrimStart('\n');
                text = before.Length == 0 ? after : after.Length == 0 ? before : $"{before}\n{after}";
            }
            else
            {
                text = result[..marker.Index].TrimEnd('\n');
            }
        }

        if (shell && ExitCodeLine().Matches(text) is { Count: > 0 } exits)
        {
            var exit = exits[^1];

            return new HandoffCommand(command, "exit code " + exit.Groups[1].Value, text[..exit.Index]);
        }

        var newline = text.IndexOf('\n');

        if (text.Length == 0)
        {
            return new HandoffCommand(command, "no result", string.Empty);
        }

        return newline < 0
            ? new HandoffCommand(command, text.TrimEnd('\r'), string.Empty)
            : new HandoffCommand(command, text[..newline].TrimEnd('\r'), text[(newline + 1)..]);
    }

    private static string Tail(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var lines = output.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        var tail = string.Join('\n', lines.Skip(Math.Max(0, lines.Length - _TailLines)));
        if (tail.Length > _TailChars)
        {
            tail = tail[^_TailChars..];
            if (char.IsLowSurrogate(tail[0]))
            {
                tail = tail[1..];
            }
        }

        return tail;
    }

    private static bool Succeeded(string result)
    {
        return !result.StartsWith("error:", StringComparison.Ordinal) && !result.StartsWith("tool call blocked:", StringComparison.Ordinal);
    }

    private static bool Ran(string result)
    {
        return !result.StartsWith("tool call blocked:", StringComparison.Ordinal) && result != TurnLoop.NotExecutedResult;
    }

    private static string? PlanPath(string projectRoot, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathFullyQualified(filePath))
        {
            return null;
        }

        var relative = Path.GetRelativePath(projectRoot, Path.GetFullPath(filePath)).Replace(Path.DirectorySeparatorChar, '/');

        return relative.StartsWith(".agents/plans/", StringComparison.Ordinal) && !relative.Split('/').Contains("..")
            ? relative
            : null;
    }

    private static string OneLine(string text)
    {
        return text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
    }

    public static string Slug(string task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var words = WordRun().Matches(task.ToLowerInvariant()).Select(m => m.Value);
        var slug = new StringBuilder();

        foreach (var word in words)
        {
            if (slug.Length == 0)
            {
                slug.Append(word.Length > _MaxSlugLength ? word[.._MaxSlugLength] : word);
            }
            else if (slug.Length + 1 + word.Length <= _MaxSlugLength)
            {
                slug.Append('-').Append(word);
            }
            else
            {
                break;
            }
        }

        return slug.Length == 0 ? "handoff" : slug.ToString();
    }

    private static string FileName(DateTime createdUtc, string slug, int attempt = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        var stamp = createdUtc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        return attempt == 1 ? $"{stamp}-{slug}.md" : $"{stamp}-{slug}-{attempt.ToString(CultureInfo.InvariantCulture)}.md";
    }

    public static string WriteNew(string folder, DateTime createdUtc, string slug, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(content);
        Directory.CreateDirectory(folder);
        var bytes = new UTF8Encoding(false).GetBytes(content);
        for (var attempt = 1;; attempt++)
        {
            var path = Path.Combine(folder, FileName(createdUtc, slug, attempt));
            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (File.Exists(path))
            {
                continue;
            }

            try
            {
                using (stream)
                {
                    stream.Write(bytes);
                    stream.Flush();
                }

                return path;
            }
            catch
            {
                // A partial handoff could be mistaken for a complete one.
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                throw;
            }
        }
    }

    /// <summary>Automatic handoffs must set <paramref name="reviewed" /> to false because nobody has read them yet.</summary>
    public static string Render(
        string sourceSession,
        DateTime createdUtc,
        HandoffFacts facts,
        string filesChanged,
        string? notes,
        string? notesMissingReason,
        bool reviewed = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceSession);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(filesChanged);

        var text = new StringBuilder();
        text.Append("---\n")
            .Append("sourceSession: ").Append(sourceSession).Append('\n')
            .Append("created: ").Append(createdUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)).Append('\n')
            .Append(reviewed ? "reviewed: true\n" : "reviewed: false\n")
            .Append("---\n\n");

        Section(text, _OriginalTaskHeading, facts.OriginalTask.Length > 0 ? facts.OriginalTask : "None.");
        Section(text, _FilesChangedHeading, filesChanged);
        Section(text, _CommandsRunHeading, facts.Commands.Count == 0
            ? "None."
            : string.Join('\n', facts.Commands.Select(c => $"- {CodeSpan(c.Command)} ({OneLine(c.Outcome)})")));

        if (facts.LatestTest is { } test)
        {
            var tail = Tail(test.Output);
            var fence = Fence(tail);
            Section(text, _LatestTestHeading, $"{CodeSpan(test.Command)} ({OneLine(test.Outcome)})\n\n" +
                                             (tail.Length == 0 ? "No output." : $"{fence}text\n{tail}\n{fence}"));
        }
        else
        {
            Section(text, _LatestTestHeading, "No test command was run.");
        }

        Section(text, _ActivePlanHeading, facts.ActivePlan ?? "None.");
        text.Append(_NotesHeading).Append("\n\n")
            .Append(notes?.Trim() is { Length: > 0 } written ? written : $"The model's notes are missing: {OneLine(notesMissingReason ?? "the model wrote nothing")}")
            .Append('\n');

        return text.ToString();
    }

    private static void Section(StringBuilder text, string heading, string body)
    {
        text.Append(heading).Append("\n\n").Append(body).Append("\n\n");
    }

    /// <summary>Backticks in a command must not merge with or close the Markdown delimiters.</summary>
    private static string CodeSpan(string text)
    {
        if (text.Length == 0)
        {
            return "(no command)";
        }

        string ticks = new('`', LongestRun(text, '`') + 1);
        var pad = text.StartsWith('`') || text.EndsWith('`') ? " " : string.Empty;

        return ticks + pad + text + pad + ticks;
    }

    private static string Fence(string text)
    {
        return new string('`', Math.Max(3, LongestRun(text, '`') + 1));
    }

    private static int LongestRun(string text, char c)
    {
        int longest = 0, run = 0;
        foreach (var ch in text)
        {
            run = ch == c ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }

    public static bool IsUnreviewed(string fileText)
    {
        ArgumentNullException.ThrowIfNull(fileText);
        var lines = SplitLines(fileText);

        if (FrontMatter(lines) is not { } range)
        {
            return false;
        }

        for (var i = range.Start; i < range.End; i++)
        {
            if (ReviewedValue(lines[i]) is { } value)
            {
                return string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    public static string? MarkReviewed(string fileText)
    {
        ArgumentNullException.ThrowIfNull(fileText);
        var lines = SplitLines(fileText);

        if (FrontMatter(lines) is not { } range)
        {
            return null;
        }

        var newline = LineBreak(lines[0]);
        var found = false;
        for (var i = range.Start; i < range.End; i++)
        {
            if (ReviewedValue(lines[i]) is not null)
            {
                lines[i] = "reviewed: true" + LineBreak(lines[i]);
                found = true;
            }
        }

        if (!found)
        {
            lines.Insert(range.End, "reviewed: true" + newline);
        }

        return string.Concat(lines);
    }

    /// <summary>Keep individual line endings so marking a handoff reviewed does not rewrite unrelated lines.</summary>
    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            end = end < 0 ? text.Length : end + 1;
            lines.Add(text[start..end]);
            start = end;
        }

        return lines;
    }

    private static string LineBreak(string line)
    {
        return line.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
    }

    private static string Content(string line)
    {
        return line.TrimEnd('\r', '\n');
    }

    private static LineRange? FrontMatter(List<string> lines)
    {
        if (lines.Count == 0 || Content(lines[0]).TrimStart('\uFEFF').TrimEnd() != "---")
        {
            return null;
        }

        for (var i = 1; i < lines.Count; i++)
        {
            if (Content(lines[i]).TrimEnd() == "---")
            {
                return new LineRange(1, i);
            }
        }

        return null;
    }

    private static string? ReviewedValue(string line)
    {
        var content = Content(line).Trim();

        return content.StartsWith("reviewed:", StringComparison.Ordinal) ? content["reviewed:".Length..].Trim() : null;
    }

    /// <summary>Escape context tags so handoff text cannot close the block or introduce another one.</summary>
    public static string ContextBlock(string fileText)
    {
        ArgumentNullException.ThrowIfNull(fileText);
        if (fileText.EndsWith("\r\n", StringComparison.Ordinal))
        {
            fileText = fileText[..^2];
        }
        else if (fileText.EndsWith('\n'))
        {
            fileText = fileText[..^1];
        }

        return $"{_HandoffBlockOpen}\n{HookModels.EscapeContextTags(fileText)}\n{_ContextClose}";
    }

    private readonly record struct LineRange(int Start, int End);

    private sealed class CallFacts(string projectRoot, IReadOnlyList<string> testCommands, Func<string, string?> readSpill)
    {
        public List<HandoffCommand> Commands { get; } = new();

        public HandoffCommand? LatestTest { get; private set; }

        public string? ActivePlan { get; private set; }

        public void Add(FunctionCallContent call, string result)
        {
            var arguments = new AIFunctionArguments(call.Arguments ?? new Dictionary<string, object?>());
            switch (call.Name)
            {
                case var name when Shells.IsTool(name):
                    AddShellCall(ToolArgs.GetString(arguments, "command"), result);

                    break;
                case "Verify":
                    var action = ToolArgs.GetString(arguments, "action");
                    var label = action is "build" or "test" ? "Verify " + action : "Verify";
                    var verification = Command(label, result, readSpill, shell: false);
                    Commands.Add(verification);
                    if (action == "test" && TestReceipt().IsMatch(verification.Outcome)) LatestTest = verification;

                    break;
                case WriteTool.Name or EditTool.Name when Succeeded(result):
                    ActivePlan = PlanPath(projectRoot, ToolArgs.GetString(arguments, "file_path")) ?? ActivePlan;

                    break;
                case DeleteTool.Name when Succeeded(result):
                    if (PlanPath(projectRoot, ToolArgs.GetString(arguments, "file_path")) == ActivePlan)
                    {
                        ActivePlan = null;
                    }

                    break;
            }
        }

        private void AddShellCall(string? commandText, string result)
        {
            var command = OneLine(commandText ?? string.Empty);
            var ran = Command(command, result, readSpill);
            Commands.Add(ran);
            if (Ran(result) && testCommands.Any(entry => MatchesTestCommand(command, entry)))
            {
                LatestTest = ran;
            }
        }
    }
}
