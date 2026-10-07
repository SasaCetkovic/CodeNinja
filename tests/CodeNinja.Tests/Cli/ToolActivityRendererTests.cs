using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class ToolActivityRendererTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-activity-").FullName;
    private readonly RecordingTerminal _terminal = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Project => Path.Combine(_root, "project");

    private ToolActivityRenderer Renderer(int width = 80)
    {
        _terminal.TerminalWidth = width;
        Directory.CreateDirectory(Project);
        return new ToolActivityRenderer(_terminal, Project);
    }

    private static AIFunction Function(string name) =>
        new ToolFunction(name, "d", """{"type":"object"}""", "read", (_, _) => Task.FromResult("ok"));

    private static (FunctionInvocationContext Context, AIFunction Function, AIFunctionArguments Arguments) Call(
        string name, IDictionary<string, object?> arguments)
    {
        var function = Function(name);
        var args = new AIFunctionArguments(arguments);
        return (new FunctionInvocationContext { Function = function, Arguments = args }, function, args);
    }

    private static ToolCallStarted Started((FunctionInvocationContext Context, AIFunction Function, AIFunctionArguments Arguments) call) =>
        new(call.Context, call.Function, call.Arguments);

    private static ToolCallCompleted Completed(
        (FunctionInvocationContext Context, AIFunction Function, AIFunctionArguments Arguments) call,
        string result, ToolCallOutcome outcome = ToolCallOutcome.Succeeded, bool started = true, string? reason = null,
        ToolFileChange? change = null) =>
        new(call.Context, call.Function, call.Arguments, started, outcome, reason, result, change);

    private string Line(string name, IDictionary<string, object?> arguments, int width = 80)
    {
        _terminal.Activity.Clear();
        var renderer = Renderer(width);
        var call = Call(name, arguments);
        renderer.Started(Started(call));
        return Assert.Single(_terminal.Activity).TrimEnd('\n');
    }

    [Fact]
    public void ReadInsideTheRootShowsTheRelativePath() =>
        Assert.Equal("Read src/a.cs", Line("Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "src", "a.cs") }));

    [Fact]
    public void PathOutsideTheRootIsShownAsGiven()
    {
        string outside = Path.Combine(_root, "elsewhere", "hosts");
        Assert.Equal("Read " + outside, Line("Read", new Dictionary<string, object?> { ["file_path"] = outside }));
        Assert.Equal("Write relative.txt", Line("Write", new Dictionary<string, object?> { ["file_path"] = "relative.txt" }));
        // A sibling folder whose name starts with the root's name is outside too.
        string sibling = Project + "-copy" + Path.DirectorySeparatorChar + "a.cs";
        Assert.Equal("Edit " + sibling, Line("Edit", new Dictionary<string, object?> { ["file_path"] = sibling }));
    }

    [Fact]
    public void JsonElementArgumentsFromTheWireAreRead()
    {
        var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            JsonSerializer.Serialize(new { file_path = Path.Combine(Project, "dir", "b.txt") }))!;
        Assert.Equal("Edit dir/b.txt", Line("Edit", arguments));
    }

    [Fact]
    public void SymbolsShowsItsPathOrName()
    {
        Assert.Equal("Symbols a.py", Line("Symbols", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "a.py") }));
        Assert.Equal("Symbols FrozenMap", Line("Symbols", new Dictionary<string, object?> { ["name"] = "FrozenMap" }));
    }

    [Theory]
    [InlineData("Grep", "pattern", "foo.*bar", "Grep foo.*bar")]
    [InlineData("Glob", "pattern", "**/*.cs", "Glob **/*.cs")]
    [InlineData("Search", "query", "Frozen", "Search Frozen")]
    [InlineData("Skill", "name", "review-guide", "Skill review-guide")]
    [InlineData("Agent", "description", "inspect repository", "Agent inspect repository")]
    [InlineData("Bash", "command", "  \n  git status\nls", "Bash git status")]
    [InlineData("PowerShell", "command", "  \n  Get-ChildItem src\nls", "PowerShell Get-ChildItem src")]
    public void MainArgumentPerTool(string tool, string key, string value, string expected)
    {
        var arguments = new Dictionary<string, object?> { ["other"] = "x", [key] = value };
        Assert.Equal(expected, Line(tool, arguments));
    }

    [Fact]
    public void LongMultiLineBashIsCutToTheWidth()
    {
        string command = "  echo " + new string('a', 200) + "\nls";
        string line = Line("Bash", new Dictionary<string, object?> { ["command"] = command }, width: 40);
        Assert.Equal(40, line.Length);
        Assert.StartsWith("Bash echo aaaa", line);
        Assert.EndsWith("a…", line);
    }

    [Fact]
    public void CutNeverSplitsASurrogatePair()
    {
        // "Grep " is 5 characters and an emoji's surrogate pair follows; a width-7 cut would keep its high surrogate.
        Assert.Equal("Grep …", Line("Grep", new Dictionary<string, object?> { ["pattern"] = "\U0001F600yz" }, width: 7));
        Assert.Equal("Grep \U0001F600…", Line("Grep", new Dictionary<string, object?> { ["pattern"] = "\U0001F600yz" }, width: 8));
    }

    [Fact]
    public void CutCountsWideCharactersAsTwoColumns()
    {
        string line = Line("Grep", new Dictionary<string, object?> { ["pattern"] = new string('語', 30) }, width: 20);
        // "Grep " and seven wide characters take 19 columns; the ellipsis is the 20th.
        Assert.Equal("Grep " + new string('語', 7) + "…", line);
        Assert.Equal(20, DisplayWidth.Of(line));

        // An odd budget leaves a column empty instead of half a character.
        line = Line("Grep", new Dictionary<string, object?> { ["pattern"] = new string('語', 30) }, width: 21);
        Assert.Equal("Grep " + new string('語', 7) + "…", line);
        Assert.Equal(20, DisplayWidth.Of(line));

        // 12 code units, but 19 columns.
        line = Line("Grep", new Dictionary<string, object?> { ["pattern"] = new string('語', 7) }, width: 18);
        Assert.Equal("Grep " + new string('語', 6) + "…", line);
    }

    [Fact]
    public void CutNeverSplitsAClusterFromItsCombiningMark()
    {
        // The wide character and its mark need two columns and one is left: the whole cluster is dropped.
        var arguments = new Dictionary<string, object?> { ["pattern"] = "ab日\u0301xyz" };
        Assert.Equal("Grep ab…", Line("Grep", arguments, width: 9));
        Assert.Equal("Grep ab日\u0301…", Line("Grep", arguments, width: 10));

        // A letter and its mark are kept or dropped together.
        arguments = new Dictionary<string, object?> { ["pattern"] = "abe\u0301\u0302xyz" };
        Assert.Equal("Grep ab…", Line("Grep", arguments, width: 8));
        Assert.Equal("Grep abe\u0301\u0302…", Line("Grep", arguments, width: 9));
    }

    [Fact]
    public void ALineWithMoreCodeUnitsThanColumnsIsPrintedWhole()
    {
        string pattern = string.Concat(Enumerable.Repeat("e\u0301", 15));
        string line = Line("Grep", new Dictionary<string, object?> { ["pattern"] = pattern }, width: 20);
        Assert.Equal("Grep " + pattern, line);
        Assert.Equal(35, line.Length);
    }

    [Fact]
    public void WideOutcomeLinesAreCutByColumns()
    {
        var renderer = Renderer(width: 20);
        var call = Call("Read", new Dictionary<string, object?> { ["file_path"] = "x" });
        renderer.Completed(Completed(call, "error: " + new string('語', 20), ToolCallOutcome.Failed, started: false));
        // Two spaces, "error: " and five wide characters take 19 columns.
        Assert.Equal(["Read x\n  error: " + new string('語', 5) + "…\n"], _terminal.Activity);
    }

    [Fact]
    public void McpAndOtherToolsShowTheirFirstArgument()
    {
        Assert.Equal("mcp__fs__read x", Line("mcp__fs__read", new Dictionary<string, object?> { ["path"] = "x", ["n"] = 2 }));
        var wire = JsonSerializer.Deserialize<Dictionary<string, object?>>("""{ "filter": { "a": [1, 2] }, "path": "x" }""")!;
        Assert.Equal("""mcp__db__query {"a":[1,2]}""", Line("mcp__db__query", wire));
        Assert.Equal("mcp__x__count 2", Line("mcp__x__count", new Dictionary<string, object?> { ["n"] = 2 }));
        Assert.Equal("InvalidToolCall Foo", Line("InvalidToolCall", new Dictionary<string, object?> { ["name"] = "Foo", ["raw"] = "{" }));
        Assert.Equal("mcp__x__ping", Line("mcp__x__ping", new Dictionary<string, object?>()));
    }

    [Fact]
    public void ControlAndFormatCharactersInArgumentsBecomeUnderscores()
    {
        Assert.Equal("Grep a_b_c d", Line("Grep", new Dictionary<string, object?> { ["pattern"] = "a\u001bb\u202ec\nd" }));
    }

    [Fact]
    public void SuccessfulCallWithoutChangeWritesNothingMore()
    {
        var renderer = Renderer();
        var call = Call("Bash", new Dictionary<string, object?> { ["command"] = "false" });
        renderer.Started(Started(call));
        // A non-zero exit is a successful call: its exit code is in the result.
        renderer.Completed(Completed(call, "exit code: 1"));
        Assert.Equal(["Bash false\n"], _terminal.Activity);
    }

    [Fact]
    public void HookBlockIsWrittenWithItsLineAsOneBlock()
    {
        var renderer = Renderer();
        var call = Call("Bash", new Dictionary<string, object?> { ["command"] = "rm x" });
        renderer.Completed(Completed(call, "tool call blocked: no\nmore", ToolCallOutcome.BlockedByHook, started: false, reason: "no\nmore"));
        Assert.Equal(["Bash rm x\n  blocked by hook: no\n"], _terminal.Activity);
    }

    [Fact]
    public void StoppedRepeatShowsItsLineAndTheRepeatCount()
    {
        var renderer = Renderer();
        var call = Call("Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "a.txt") });
        renderer.Completed(Completed(call, "tool call blocked: this exact call (same tool, same arguments) already ran 3 times",
            ToolCallOutcome.StoppedRepeated, started: false, reason: "repeated 3 times"));
        Assert.Equal(["Read a.txt\n  stopped: repeated 3 times\n"], _terminal.Activity);
    }

    [Fact]
    public void GateBlockShowsTheGatesReason()
    {
        var renderer = Renderer();
        var call = Call("Write", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "a.txt") });
        renderer.Completed(Completed(call, "tool call blocked: not available in ask mode", ToolCallOutcome.BlockedByGate,
            started: false, reason: "not available in ask mode"));
        Assert.Equal(["Write a.txt\n  blocked by mode gate: not available in ask mode\n"], _terminal.Activity);
    }

    [Fact]
    public void ToolErrorShowsTheFirstLineOfTheResult()
    {
        var renderer = Renderer();
        string missing = Path.Combine(Project, "nope.txt");
        var call = Call("Read", new Dictionary<string, object?> { ["file_path"] = missing });
        renderer.Started(Started(call));
        renderer.Completed(Completed(call, $"error: file not found: {missing}\nsecond line", ToolCallOutcome.Failed));
        Assert.Equal(["Read nope.txt\n", $"  error: file not found: {missing}\n"], _terminal.Activity);
    }

    [Fact]
    public void OutcomeLinesAreSafeAndCut()
    {
        var renderer = Renderer(width: 20);
        var call = Call("Read", new Dictionary<string, object?> { ["file_path"] = "x" });
        renderer.Completed(Completed(call, "error: \u001b[31mred and a long tail", ToolCallOutcome.Failed, started: false));
        Assert.Equal(["Read x\n  error: _[31mred a…\n"], _terminal.Activity);
    }

    [Fact]
    public void EditShowsItsDiffUnderItsLine()
    {
        var renderer = Renderer();
        string file = Path.Combine(Project, "a.txt");
        string before = string.Concat(Enumerable.Range(1, 10).Select(i => i + "\n"));
        var call = Call("Edit", new Dictionary<string, object?> { ["file_path"] = file });
        renderer.Started(Started(call));
        renderer.Completed(Completed(call, "The file has been updated (1 replacement).",
            change: new ToolFileChange(file, before, before.Replace("4\n", "four\n"))));
        Assert.Equal(["Edit a.txt\n", "  @@ -1,7 +1,7 @@\n   1\n   2\n   3\n  -4\n  +four\n   5\n   6\n   7\n"], _terminal.Activity);
    }

    [Fact]
    public void PostToolUseBlockedEditShowsItsOutcomeThenItsDiff()
    {
        var renderer = Renderer();
        var call = Call("Edit", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "a.txt") });
        renderer.Started(Started(call));
        renderer.Completed(Completed(call, "updated\nlint failed\nsee log", ToolCallOutcome.BlockedByHook,
            reason: "lint failed\nsee log", change: new ToolFileChange("a", "x\n", "y\n")));
        Assert.Equal(["Edit a.txt\n", "  blocked by hook: lint failed\n  @@ -1 +1 @@\n  -x\n  +y\n"], _terminal.Activity);
    }

    [Fact]
    public void UnchangedFileShowsNoDiff()
    {
        var renderer = Renderer();
        var call = Call("Write", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "a.txt") });
        renderer.Started(Started(call));
        renderer.Completed(Completed(call, "updated", change: new ToolFileChange("a", "x\n", "x\n")));
        Assert.Equal(["Write a.txt\n"], _terminal.Activity);
    }

    [Fact]
    public void ChangeOverTheDiffBudgetWritesNothingMore()
    {
        var renderer = Renderer();
        var call = Call("Edit", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "many.txt") });
        string before = string.Concat(Enumerable.Range(1, UnifiedDiff.MaxInputLines / 2 + 1).Select(i => i + "\n"));
        renderer.Started(Started(call));
        renderer.Completed(Completed(call, "The file has been updated (1 replacement).",
            change: new ToolFileChange("many", before, before.Replace("\n4\n", "\nfour\n"))));
        Assert.Equal(["Edit many.txt\n"], _terminal.Activity);
    }

    [Fact]
    public void NewFileShowsAddedLines()
    {
        var renderer = Renderer();
        var call = Call("Write", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "n.txt") });
        renderer.Started(Started(call));
        renderer.Completed(Completed(call, "File created", change: new ToolFileChange("n", null, "l1\nl2\nl3\n")));
        Assert.Equal("  @@ -0,0 +1,3 @@\n  +l1\n  +l2\n  +l3\n", _terminal.Activity[1]);
    }

    [Fact]
    public void DeletedFileShowsRemovedLinesUnderItsRelativePath()
    {
        var renderer = Renderer();
        var call = Call("Delete", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "src", "old.txt") });
        renderer.Started(Started(call));
        renderer.Completed(Completed(call, "Deleted", change: new ToolFileChange("old", "l1\nl2\n", string.Empty)));
        Assert.Equal(["Delete src/old.txt\n", "  @@ -1,2 +0,0 @@\n  -l1\n  -l2\n"], _terminal.Activity);
    }

    [Theory]
    [InlineData(20, 5, "lines")]
    [InlineData(16, 1, "line")]
    public void LongDiffIsCappedAtSixteenLines(int fileLines, int more, string noun)
    {
        var renderer = Renderer();
        var call = Call("Write", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "n.txt") });
        renderer.Started(Started(call));
        string text = string.Concat(Enumerable.Range(1, fileLines).Select(i => "l" + i + "\n"));
        renderer.Completed(Completed(call, "File created", change: new ToolFileChange("n", null, text)));
        string[] lines = _terminal.Activity[1].TrimEnd('\n').Split('\n');
        Assert.Equal(17, lines.Length);
        Assert.Equal($"  @@ -0,0 +1,{fileLines} @@", lines[0]);
        Assert.Equal("  +l15", lines[15]);
        Assert.Equal($"  … {more} more {noun}", lines[16]);
    }

    [Fact]
    public void DiffLinesAreNotCutAndHideControlCharacters()
    {
        var renderer = Renderer(width: 20);
        var call = Call("Write", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "n.txt") });
        renderer.Started(Started(call));
        string content = "\u001b\u202e" + new string('x', 40) + "\tend\n";
        renderer.Completed(Completed(call, "File created", change: new ToolFileChange("n", null, content)));
        Assert.Equal("  @@ -0,0 +1 @@\n  +__" + new string('x', 40) + "\tend\n", _terminal.Activity[1]);
    }

    [Fact]
    public void InterleavedCallLineIsWrittenAgainBeforeItsDiff()
    {
        var renderer = Renderer();
        var edit = Call("Edit", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "a.txt") });
        var read = Call("Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "b.txt") });
        renderer.Started(Started(edit));
        renderer.Started(Started(read));
        renderer.Completed(Completed(read, "contents"));
        renderer.Completed(Completed(edit, "updated", change: new ToolFileChange("a", "x\n", "y\n")));
        Assert.Equal(["Edit a.txt\n", "Read b.txt\n", "Edit a.txt\n  @@ -1 +1 @@\n  -x\n  +y\n"], _terminal.Activity);
    }

    [Fact]
    public void StatusLineBetweenACallAndItsOutcomeRepeatsTheCallLine()
    {
        var renderer = Renderer();
        var call = Call("Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "a.txt") });
        renderer.Started(Started(call));
        renderer.WriteStatus("Agent s.1: started: x (profile 'p')");
        renderer.Completed(Completed(call, "error: boom", ToolCallOutcome.Failed));
        Assert.Equal(
            ["out:Read a.txt\n", "err:Agent s.1: started: x (profile 'p')", "out:Read a.txt\n  error: boom\n"],
            _terminal.Writes);
    }

    private ToolActivityRenderer RewritableRenderer(int width = 80)
    {
        var renderer = Renderer(width);
        _terminal.Rewritable = true;
        return renderer;
    }

    [Fact]
    public void ProgressLinesRewriteTheirOwnLineAndTheFinishLineReplacesIt()
    {
        var renderer = RewritableRenderer();
        var child = new object();
        renderer.WriteStatus("Agent s.1: started: x (profile 'p')");
        renderer.WriteProgress(child, "Agent s.1: 1 tool call");
        renderer.WriteProgress(child, "Agent s.1: 2 tool calls");
        renderer.WriteProgress(child, "Agent s.1: 3 tool calls");
        renderer.WriteStatus("Agent s.1: completed (3 tool calls)", child);
        Assert.Equal([
            "err:Agent s.1: started: x (profile 'p')", "err:Agent s.1: 1 tool call", "replace:Agent s.1: 2 tool calls",
            "replace:Agent s.1: 3 tool calls", "replace:Agent s.1: completed (3 tool calls)"], _terminal.Writes);
    }

    [Fact]
    public void AnotherLineAfterAProgressLineMakesTheNextProgressANewLine()
    {
        var renderer = RewritableRenderer();
        var child = new object();
        var call = Call("Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "a.txt") });
        var failed = Call("Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "b.txt") });
        renderer.WriteProgress(child, "Agent s.1: 1 tool call");
        renderer.Started(Started(call));
        renderer.WriteProgress(child, "Agent s.1: 2 tool calls");
        renderer.WriteProgress(child, "Agent s.1: 3 tool calls");
        renderer.WriteStatus("Skill warning");
        renderer.WriteProgress(child, "Agent s.1: 4 tool calls");
        renderer.Completed(Completed(failed, "error: boom", ToolCallOutcome.Failed, started: false));
        renderer.WriteStatus("Agent s.1: completed (4 tool calls)", child);
        Assert.Equal([
            "err:Agent s.1: 1 tool call", "out:Read a.txt\n", "err:Agent s.1: 2 tool calls", "replace:Agent s.1: 3 tool calls",
            "err:Skill warning", "err:Agent s.1: 4 tool calls", "out:Read b.txt\n  error: boom\n",
            "err:Agent s.1: completed (4 tool calls)"], _terminal.Writes);
    }

    [Fact]
    public void InterleavedChildrenNeverRewriteEachOthersLines()
    {
        var renderer = RewritableRenderer();
        var a = new object();
        var b = new object();
        renderer.WriteProgress(a, "Agent s.1: 1 tool call");
        renderer.WriteProgress(b, "Agent s.2: 1 tool call");
        renderer.WriteProgress(a, "Agent s.1: 2 tool calls");
        renderer.WriteStatus("Agent s.2: completed (1 tool call)", b);
        renderer.WriteStatus("Agent s.1: completed (2 tool calls)", a);
        Assert.Equal([
            "err:Agent s.1: 1 tool call", "err:Agent s.2: 1 tool call", "err:Agent s.1: 2 tool calls",
            "err:Agent s.2: completed (1 tool call)", "err:Agent s.1: completed (2 tool calls)"], _terminal.Writes);
    }

    [Fact]
    public void ProgressLineIsTheLastCallLineNoMore()
    {
        var renderer = RewritableRenderer();
        var call = Call("Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "a.txt") });
        renderer.Started(Started(call));
        renderer.WriteProgress(new object(), "Agent s.1: 1 tool call");
        renderer.Completed(Completed(call, "error: boom", ToolCallOutcome.Failed));
        Assert.Equal(["out:Read a.txt\n", "err:Agent s.1: 1 tool call", "out:Read a.txt\n  error: boom\n"], _terminal.Writes);
    }

    [Fact]
    public void NonRewritableTerminalGetsNoProgressLinesAndAPlainFinishLine()
    {
        var renderer = Renderer();
        var child = new object();
        renderer.WriteStatus("Agent s.1: started: x (profile 'p')");
        renderer.WriteProgress(child, "Agent s.1: 1 tool call");
        renderer.WriteStatus("Agent s.1: completed (1 tool call)", child);
        Assert.Equal(["err:Agent s.1: started: x (profile 'p')", "err:Agent s.1: completed (1 tool call)"], _terminal.Writes);
    }

    [Fact]
    public void FinishLineWithoutProgressIsANewLine()
    {
        var renderer = RewritableRenderer();
        renderer.WriteStatus("Agent s.1: completed (0 tool calls)", new object());
        Assert.Equal(["err:Agent s.1: completed (0 tool calls)"], _terminal.Writes);
    }

    [Fact]
    public void ProgressAndFinishLinesAreCutToTheWidth()
    {
        var renderer = RewritableRenderer(width: 12);
        var child = new object();
        renderer.WriteProgress(child, "Agent s.1: 1 tool call");
        renderer.WriteStatus("Agent s.1: completed (1 tool call)", child);
        renderer.WriteStatus("Agent s.1: started: a long line (profile 'p')");
        Assert.Equal(["err:Agent s.1: …", "replace:Agent s.1: …", "err:Agent s.1: started: a long line (profile 'p')"],
            _terminal.Writes);
    }

    [Fact]
    public void ProgressWriteExceptionPropagates()
    {
        var renderer = RewritableRenderer();
        _terminal.ThrowOnError = true;
        var child = new object();
        Assert.Throws<IOException>(() => renderer.WriteProgress(child, "Agent s.1: 1 tool call"));
        Assert.Throws<IOException>(() => renderer.WriteStatus("Agent s.1: completed (1 tool call)", child));
    }

    [Fact]
    public void TerminalsWithInjectedWritersCannotRewriteAndWriteAReplacedLineAsANewOne()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var oneShot = new OneShotTerminal(stdout, stderr);
        using var console = new ConsoleTerminal(new StringReader(""), stdout, stderr);
        foreach (ITerminal terminal in new ITerminal[] { oneShot, console })
        {
            Assert.False(terminal.CanReplaceErrorLine);
            terminal.ReplaceErrorLine("line");
        }
        Assert.Empty(stdout.ToString());
        Assert.Equal("line" + Environment.NewLine + "line" + Environment.NewLine, stderr.ToString());
    }

    [Theory]
    [InlineData(false, "xterm-256color", true)]
    [InlineData(true, "xterm-256color", false)]
    [InlineData(false, "dumb", false)]
    [InlineData(false, "", false)]
    [InlineData(false, null, false)]
    public void StderrIsRewritableOnlyWhenNotRedirectedAndTermIsAKnownTerminal(bool redirected, string? term, bool expected) =>
        Assert.Equal(expected, ErrorLineRewritable.Evaluate(redirected, term));

    [Fact]
    public void RewritableTerminalsMoveUpClearAndWriteTheLine()
    {
        var stderr = new StringWriter();
        using var oneShot = new OneShotTerminal(new StringWriter(), stderr, rewritableError: true);
        using var console = new ConsoleTerminal(new StringReader(""), new StringWriter(), stderr, rewritableError: true);
        foreach (ITerminal terminal in new ITerminal[] { oneShot, console })
        {
            Assert.True(terminal.CanReplaceErrorLine);
            terminal.ReplaceErrorLine("line");
        }
        Assert.Equal("\u001b[1A\r\u001b[2Kline\n\u001b[1A\r\u001b[2Kline\n", stderr.ToString());
    }

    [Fact]
    public void ConsoleTerminalWritesANewLineWhenStdoutLeftTheCursorMidLine()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var console = new ConsoleTerminal(new StringReader(""), stdout, stderr, rewritableError: true);

        console.Write("partial");
        console.ReplaceErrorLine("line");

        Assert.Equal("line" + Environment.NewLine, stderr.ToString());
    }

    [Fact]
    public void NonRewritableFinishLineIsNotCut()
    {
        var renderer = Renderer(width: 12);
        string finish = "Agent s.1: completed (32 tool calls)";
        renderer.WriteStatus(finish, new object());
        Assert.Equal(["err:" + finish], _terminal.Writes);
    }

    [Fact]
    public void StatusWriteExceptionPropagates()
    {
        var renderer = Renderer();
        _terminal.ThrowOnError = true;
        Assert.Throws<IOException>(() => renderer.WriteStatus("Agent x: started"));
    }

    [Fact]
    public async Task ConcurrentWritesAreWholeBlocks()
    {
        var renderer = Renderer();
        var tasks = Enumerable.Range(0, 8).Select(n => Task.Run(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                var call = Call("Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, $"f{n}-{i}.txt") });
                renderer.Started(Started(call));
                renderer.WriteStatus($"Agent {n}: {i} tool calls");
                renderer.Completed(Completed(call, "error: x", ToolCallOutcome.Failed));
            }
        })).ToArray();
        await Task.WhenAll(tasks);
        Assert.All(_terminal.Activity, block =>
        {
            string[] lines = block.TrimEnd('\n').Split('\n');
            Assert.Matches(@"^Read f\d-\d+\.txt$", lines[0]);
            if (lines.Length > 1) Assert.Equal(["  error: x"], lines[1..]);
        });
        Assert.Equal(8 * 50 * 2, _terminal.Activity.Count);
    }

    [Fact]
    public void ConsoleTerminalStartsToolActivityOnANewLine()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader("typed\n"), stdout, stderr, width: 50) { ReasoningVisible = true };

        terminal.Write("partial");
        terminal.WriteToolActivity("Read a\n");
        terminal.WriteToolActivity("Read b\n");
        terminal.Write("done\n");
        terminal.WriteToolActivity("Read c\n");
        terminal.WriteReasoningDelta("thinking");
        terminal.WriteToolActivity("Read d\n");
        terminal.Write("text");
        terminal.WriteLine();
        terminal.WriteToolActivity("Read e\n");

        Assert.Equal("partial\nRead a\nRead b\ndone\nRead c\n\u001b[2mthinking\u001b[0m\nRead d\ntext\nRead e\n",
            stdout.ToString().Replace("\r\n", "\n"));
        Assert.Empty(stderr.ToString());
        Assert.Equal(50, terminal.Width);
    }

    [Fact]
    public void ConsoleTerminalCollapsedReasoningLeavesTheCursorAtALineStart()
    {
        var stdout = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader(""), stdout, new StringWriter()) { ReasoningVisible = true };

        terminal.WriteReasoningDelta("x");
        terminal.CollapseReasoning(TimeSpan.FromSeconds(2));
        terminal.WriteToolActivity("Read a\n");

        Assert.Equal("\u001b[2mx\u001b[0m\n\u001b[2mthought for 2s\u001b[0m\nRead a\n", stdout.ToString().Replace("\r\n", "\n"));
    }

    [Fact]
    public void ConsoleTerminalCountsErrorsRetriesAndInputAsLineEnds()
    {
        var stdout = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader("typed\n"), stdout, new StringWriter());

        terminal.Write("a");
        terminal.WriteError("on stderr");
        terminal.WriteToolActivity("Read a\n");
        terminal.Write("> ");
        Assert.Equal("typed", terminal.ReadLine());
        terminal.WriteToolActivity("Read b\n");
        terminal.Write("c");
        terminal.WriteRetry("malformed");
        terminal.WriteToolActivity("Read c\n");

        // The retry line ends its line (the turn loop breaks streamed text before it), so no break is added.
        Assert.Equal("aRead a\n> Read b\nc↻ retrying: malformed\nRead c\n", stdout.ToString().Replace("\r\n", "\n"));
        Assert.Equal(80, terminal.Width);
    }

    [Fact]
    public void OneShotTerminalWritesToolActivityToStderr()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var terminal = new OneShotTerminal(stdout, stderr, width: 33);

        terminal.WriteToolActivity("Read a\n  error: x\n");

        Assert.Empty(stdout.ToString());
        Assert.Equal("Read a\n  error: x\n", stderr.ToString());
        Assert.Equal(33, terminal.Width);
        Assert.Equal(80, new OneShotTerminal(stdout, stderr).Width);
    }

    internal sealed class RecordingTerminal : ITerminal
    {
        public int TerminalWidth = 80;
        public bool ThrowOnError;
        public bool Rewritable;
        public bool CanReplaceErrorLine => Rewritable;
        public void ReplaceErrorLine(string line)
        {
            if (ThrowOnError) throw new IOException("status write failed");
            Writes.Add("replace:" + line);
        }
        public List<string> Writes { get; } = [];
        public List<string> Activity { get; } = [];
        public bool ReasoningVisible { get; set; }
        public int Width => TerminalWidth;
        public string? ReadLine() => null;
        public void WriteToolActivity(string lines)
        {
            Activity.Add(lines);
            Writes.Add("out:" + lines);
        }
        public void Write(string text) { }
        public void WriteLine(string? line = null) { }
        public void WriteReasoningDelta(string delta) { }
        public void CollapseReasoning(TimeSpan duration) { }
        public void WriteRetry(string reason) { }
        public void WriteError(string error)
        {
            if (ThrowOnError) throw new IOException("status write failed");
            Writes.Add("err:" + error);
        }
        public IDisposable RegisterTurnCancellation(CancellationTokenSource cts) => new Scope();
        private sealed class Scope : IDisposable { public void Dispose() { } }
    }
}
