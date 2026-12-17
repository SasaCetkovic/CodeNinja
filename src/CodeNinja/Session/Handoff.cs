using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
///     One model shell call (<c>Bash</c> or <c>PowerShell</c>) of a transcript: its command, its outcome
///     (<c>exit code N</c>, or the result's first line when it has no exit code line) and its output without the outcome
///     line.
/// </summary>
public sealed record HandoffCommand(string Command, string Outcome, string Output);

/// <summary>
///     The facts of a handoff the harness takes from a transcript: the original task, every model shell call,
///     the latest one that ran a test command (null when none did; a call that was blocked or not executed did not run)
///     and the active plan's project-relative path (null when there is none).
/// </summary>
public sealed record HandoffFacts(string OriginalTask, IReadOnlyList<HandoffCommand> Commands, HandoffCommand? LatestTest, string? ActivePlan);

/// <summary>
///     The pure parts of <c>/handoff</c>: the facts taken from a transcript, the test-command match, the file name,
///     the file text, the <c>&lt;cn-context kind="handoff"&gt;</c> block and the notes prompt. Nothing here reads the disk
///     except through the spill reader it is given, and nothing writes but <see cref="WriteNew" />.
/// </summary>
public static partial class Handoff
{
    /// <summary>The folder handoff files are written to, relative to the project root.</summary>
    public const string Folder = ".agents/handoffs";

    /// <summary>Lines of the latest test output the file keeps, at most <see cref="_TailChars" /> characters.</summary>
    private const int _TailLines = 40;

    private const int _TailChars = 4000;

    /// <summary>The longest slug in a file name.</summary>
    private const int _MaxSlugLength = 40;

    private const string _OriginalTaskHeading = "## Original task";
    private const string _FilesChangedHeading = "## Files changed";
    private const string _CommandsRunHeading = "## Commands run";
    private const string _LatestTestHeading = "## Latest test output";
    private const string _ActivePlanHeading = "## Active plan";
    private const string _NotesHeading = "## Notes";

    /// <summary>The user prompt of the notes request: the model's part of the file.</summary>
    public const string NotesPrompt =
        "Write handoff notes for a fresh session that continues this work without this conversation. The harness " +
        "already records the original task, the files changed, the commands run with their exit codes, the latest test " +
        "output and the active plan, so do not repeat them. Do not call any tools. Answer in Markdown with exactly these " +
        "three sections, and nothing before or after them:\n\n" +
        "### Decisions\nWhat was decided, and why.\n\n" +
        "### Dead ends\nWhat was tried and did not work, and why.\n\n" +
        "### Next steps\nWhat remains to be done, in order.\n\n" +
        "Be brief and specific: name files, functions and commands.";

    /// <summary>The user prompt a one-shot run's fresh session runs after an automatic handoff.</summary>
    public const string ContinuePrompt =
        "Continue the original task from the handoff above. When it is done, give your final answer.";

    /// <summary>
    ///     The missing-notes reason when the context is too full for the notes request: it was skipped, or the provider
    ///     rejected it as too long.
    /// </summary>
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

    /// <summary>
    ///     The facts of <paramref name="transcript" />.
    /// </summary>
    /// <param name="projectRoot">The project root the active plan's path is made relative to.</param>
    /// <param name="testCommands">The <c>handoff.testCommands</c> entries.</param>
    /// <param name="readSpill">Reads a truncated result's spill file by the path its marker names; null when it cannot.</param>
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

    /// <summary>The text of every tool result in <paramref name="transcript" />, by call id (a later result wins).</summary>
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

    /// <summary>
    ///     The original task in a first user message's text: the prompt after its leading <c>&lt;cn-context …&gt;</c>
    ///     blocks, or, when one of them is a <c>handoff</c> block, the text under its <c>## Original task</c> heading, so a
    ///     chain of handoffs keeps the first task.
    /// </summary>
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

    /// <summary>
    ///     The text under <c>## Original task</c> in a handoff file's text, up to <c>## Files changed</c>, the heading
    ///     <see cref="Render" /> writes right after it (so a task holding another heading line is kept whole); null when the
    ///     heading is not there.
    /// </summary>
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

    /// <summary>Undoes <see cref="HookModels.EscapeContextTags" />.</summary>
    private static string Unescape(string text)
    {
        return EscapedContextTag().Replace(text, m => "<" + m.Groups[1].Value + m.Groups[2].Value);
    }

    /// <summary>
    ///     Whether <paramref name="command" /> runs the test command <paramref name="entry" />: the entry, trimmed, appears in it
    ///     with a word boundary on both sides, where a boundary is the start or end of the text, whitespace, or one of
    ///     <c>;&amp;|(){}</c>.
    /// </summary>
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

    /// <summary>
    ///     A shell call's outcome and output. A truncated result is read from its spill file when that file can be
    ///     read; otherwise its kept part is used. The outcome is <c>exit code N</c> from the output's last
    ///     <c>exit code: N</c> line, and the output is what precedes that line; without one, the outcome is the result's
    ///     first line and the output the rest.
    /// </summary>
    private static HandoffCommand Command(string command, string result, Func<string, string?> readSpill)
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

        if (ExitCodeLine().Matches(text) is { Count: > 0 } exits)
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

    /// <summary>The last <see cref="_TailLines" /> lines of <paramref name="output" />, at most <see cref="_TailChars" /> characters.</summary>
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

    /// <summary>Whether a <c>Write</c> or <c>Edit</c> result reports success.</summary>
    private static bool Succeeded(string result)
    {
        return !result.StartsWith("error:", StringComparison.Ordinal) && !result.StartsWith("tool call blocked:", StringComparison.Ordinal);
    }

    /// <summary>Whether a shell result shows the command ran: it was not blocked and was not left unexecuted.</summary>
    private static bool Ran(string result)
    {
        return !result.StartsWith("tool call blocked:", StringComparison.Ordinal) && result != TurnLoop.NotExecutedResult;
    }

    /// <summary>The project-relative path of <paramref name="filePath" /> when it is inside <c>.agents/plans/</c>, else null.</summary>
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

    /// <summary>Line breaks become spaces.</summary>
    private static string OneLine(string text)
    {
        return text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
    }

    /// <summary>
    ///     The slug of a file name: the lowercase ASCII letter and digit runs of <paramref name="task" /> joined by
    ///     <c>-</c>, whole words while they fit in <see cref="_MaxSlugLength" /> characters (a longer first word is cut), and
    ///     <c>handoff</c> when there are none.
    /// </summary>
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

    /// <summary>
    ///     The file name <c>&lt;yyyyMMddTHHmmssZ&gt;-&lt;slug&gt;.md</c>; for <paramref name="attempt" /> 2 and up the name gets
    ///     <c>-&lt;attempt&gt;</c> before <c>.md</c>.
    /// </summary>
    private static string FileName(DateTime createdUtc, string slug, int attempt = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        var stamp = createdUtc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        return attempt == 1 ? $"{stamp}-{slug}.md" : $"{stamp}-{slug}-{attempt.ToString(CultureInfo.InvariantCulture)}.md";
    }

    /// <summary>
    ///     Writes <paramref name="content" /> as UTF-8 to a new file in <paramref name="folder" /> (created when missing),
    ///     named by <see cref="FileName" />, never replacing a file: an existing name gets <c>-2</c>, <c>-3</c>, and so on.
    ///     Returns the path written. A write that fails after the file was created deletes that file and rethrows.
    /// </summary>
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
                // Taken: try the next suffix.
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
                // A file this call created but could not fill is not left behind.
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

    /// <summary>
    ///     The handoff file's text: front matter (<c>sourceSession</c>, <c>created</c>, <c>reviewed</c>), the five facts
    ///     sections and <c>## Notes</c>, holding <paramref name="notes" /> or, when it is null,
    ///     <c>The model's notes are missing: &lt;reason&gt;</c>.
    /// </summary>
    /// <param name="filesChanged">The files-changed fact as it is shown: lines, or one <c>Not available: …</c>/<c>None.</c> line.</param>
    /// <param name="reviewed">False for an automatic handoff nobody has read yet; <c>/handoff</c> writes true.</param>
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

    /// <summary>A Markdown code span holding <paramref name="text" />, whatever backticks it contains.</summary>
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

    /// <summary>A code fence longer than any backtick run in <paramref name="text" />, at least three backticks.</summary>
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

    /// <summary>
    ///     Whether a handoff file's front matter, between its leading <c>---</c> lines, has <c>reviewed: false</c>, the value
    ///     matched ignoring case.
    /// </summary>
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

    /// <summary>
    ///     <paramref name="fileText" /> with its front matter's <c>reviewed:</c> line set to <c>reviewed: true</c>, inserted
    ///     before the closing <c>---</c> when there is none; null when the text has no front matter. Every other line,
    ///     line breaks included, is kept as it is.
    /// </summary>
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

    /// <summary>The lines of <paramref name="text" />, each with its own line break (the last one may have none).</summary>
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

    /// <summary>
    ///     The front matter's lines, from after the opening <c>---</c> to before the closing one; null when the first line
    ///     is not <c>---</c> or nothing closes it.
    /// </summary>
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

    /// <summary>The value of a <c>reviewed:</c> front matter line, trimmed; null for any other line.</summary>
    private static string? ReviewedValue(string line)
    {
        var content = Content(line).Trim();

        return content.StartsWith("reviewed:", StringComparison.Ordinal) ? content["reviewed:".Length..].Trim() : null;
    }

    /// <summary>
    ///     The <c>&lt;cn-context kind="handoff"&gt;</c> block carrying a handoff file's text into a fresh session's first
    ///     user message; one trailing newline of the text is dropped, and any opening or closing <c>cn-context</c> sequence
    ///     inside it is escaped with <see cref="HookModels.EscapeContextTags" />, as for a plan block.
    /// </summary>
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

    /// <summary>The lines from <c>Start</c> up to, not including, <c>End</c>.</summary>
    private readonly record struct LineRange(int Start, int End);

    /// <summary>
    ///     Collects the facts of a transcript's model calls, taken in transcript order: every shell call, the latest one
    ///     that ran a test command, and the active plan (the last plan written or edited, unless it was deleted since).
    /// </summary>
    private sealed class CallFacts(string projectRoot, IReadOnlyList<string> testCommands, Func<string, string?> readSpill)
    {
        public List<HandoffCommand> Commands { get; } = new();

        public HandoffCommand? LatestTest { get; private set; }

        public string? ActivePlan { get; private set; }

        /// <param name="result">The call's result text; empty when it has none.</param>
        public void Add(FunctionCallContent call, string result)
        {
            var arguments = new AIFunctionArguments(call.Arguments ?? new Dictionary<string, object?>());
            switch (call.Name)
            {
                case BashTool.Name or PowerShellTool.Name:
                    AddShellCall(ToolArgs.GetString(arguments, "command"), result);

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
