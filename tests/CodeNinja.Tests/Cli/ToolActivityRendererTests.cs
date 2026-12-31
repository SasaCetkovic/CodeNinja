using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class ToolActivityRendererTests
{
    // Rendering is lexical. Keep even the absolute paths within the 80-column fixture.
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\cn-activity" : "/cn-activity";
    private static readonly string Project = Path.Combine(Root, "project");
    private readonly RecordingTerminal _terminal = new();

    private ToolActivityRenderer Renderer(int width = 80)
    {
        _terminal.TerminalWidth = width;
        return new ToolActivityRenderer(_terminal, Project);
    }

    private static AIFunction Function(string name) =>
        new ToolFunction(name, "d", """{"type":"object"}""", ToolAccess.Read, (_, _) => Task.FromResult("ok"));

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
        string result, ToolCallOutcome outcome = ToolCallOutcome.Succeeded, bool started = true, ToolFileChange? change = null) =>
        new(call.Context, call.Function, call.Arguments, started, outcome, null, result, change);

    private string Line(string name, IDictionary<string, object?> arguments, int width = 80)
    {
        _terminal.Activity.Clear();
        var renderer = Renderer(width);
        var call = Call(name, arguments);
        renderer.Started(Started(call));
        return Assert.Single(_terminal.Activity).TrimEnd('\n');
    }

    /// <summary>The blocks a successful call of <paramref name="tool"/> on <paramref name="file"/> writes for its change.</summary>
    private string[] Change(string tool, string file, ToolFileChange change)
    {
        _terminal.Activity.Clear();
        var renderer = Renderer();
        var call = Call(tool, new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, file) });
        renderer.Started(Started(call));
        renderer.Completed(Completed(call, "updated", change: change));
        return [.. _terminal.Activity];
    }

    private static string Numbered(int count, string prefix = "") =>
        string.Concat(Enumerable.Range(1, count).Select(i => prefix + i + "\n"));

    [Fact]
    public void TheCallLineShowsTheToolAndItsMainArgument_PathsRelativeInsideTheRootAndAsGivenOutside()
    {
        Assert.Equal("Read src/a.cs", Line("Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "src", "a.cs") }));
        string outside = Path.Combine(Root, "elsewhere", "hosts");
        Assert.Equal("Read " + outside, Line("Read", new Dictionary<string, object?> { ["file_path"] = outside }));
        Assert.Equal("Write relative.txt", Line("Write", new Dictionary<string, object?> { ["file_path"] = "relative.txt" }));
        // A sibling folder whose name starts with the root's name is outside too.
        string sibling = Project + "-copy" + Path.DirectorySeparatorChar + "a.cs";
        Assert.Equal("Edit " + sibling, Line("Edit", new Dictionary<string, object?> { ["file_path"] = sibling }));
        // Arguments from the wire are JSON elements.
        var wire = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            JsonSerializer.Serialize(new { file_path = Path.Combine(Project, "dir", "b.txt") }, TestJson.Options), TestJson.Options)!;
        Assert.Equal("Edit dir/b.txt", Line("Edit", wire));

        // Each tool's main argument, whatever else the call has.
        foreach (var (tool, key, value, expected) in new[]
        {
            ("Symbols", "name", "FrozenMap", "Symbols FrozenMap"),
            ("Symbols", "file_path", Path.Combine(Project, "src", "Mcp"), "Symbols src/Mcp"),
            ("Symbols", "file_path", Project, "Symbols ."),
            ("Grep", "pattern", "foo.*bar", "Grep foo.*bar"),
            ("Glob", "pattern", "**/*.cs", "Glob **/*.cs"),
            ("Search", "query", "Frozen", "Search Frozen"),
            ("Skill", "name", "review-guide", "Skill review-guide"),
            ("Agent", "description", "inspect repository", "Agent inspect repository"),
            ("Bash", "command", "  git status\nls", "Bash   git status\n  ls"),
            ("PowerShell", "command", "Get-ChildItem src\nls", "PowerShell Get-ChildItem src\n  ls")
        })
        {
            Assert.Equal(expected, Line(tool, new Dictionary<string, object?> { ["other"] = "x", [key] = value }));
        }

        // LSP shows its operation and the relative path, with the line when the operation has one.
        Assert.Equal("LSP findReferences src/greet.go:4", Line("LSP", new Dictionary<string, object?>
        {
            ["operation"] = "findReferences", ["file_path"] = Path.Combine(Project, "src", "greet.go"), ["line"] = 4, ["symbol"] = "Greet"
        }));
        Assert.Equal("LSP documentSymbol src/greet.go", Line("LSP", new Dictionary<string, object?>
        {
            ["file_path"] = Path.Combine(Project, "src", "greet.go"), ["operation"] = "documentSymbol"
        }));

        // ChatPost shows its mentions and the start of its text; ChatRead its after_id.
        var post = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            """{ "text": "  Parser.cs:88 drops the BOM\nmore", "mentions": ["@main", "agent-2"] }""", TestJson.Options)!;
        Assert.Equal("ChatPost @main @agent-2 Parser.cs:88 drops the BOM", Line("ChatPost", post));
        Assert.Equal("ChatPost hi", Line("ChatPost", new Dictionary<string, object?> { ["text"] = "hi" }));
        Assert.Equal("ChatRead after_id 12", Line("ChatRead", new Dictionary<string, object?> { ["after_id"] = 12, ["limit"] = 5 }));
        Assert.Equal("ChatRead after_id 0", Line("ChatRead", new Dictionary<string, object?>()));

        // RequestInput shows the first line of its question.
        Assert.Equal("RequestInput Which port?", Line("RequestInput", new Dictionary<string, object?> { ["question"] = "  Which port?\nThe config names none." }));

        // MCP and other tools show their first argument, a JSON value as compact JSON, or just their name.
        Assert.Equal("mcp__fs__read x", Line("mcp__fs__read", new Dictionary<string, object?> { ["path"] = "x", ["n"] = 2 }));
        var query = JsonSerializer.Deserialize<Dictionary<string, object?>>("""{ "filter": { "a": [1, 2] }, "path": "x" }""", TestJson.Options)!;
        Assert.Equal("""mcp__db__query {"a":[1,2]}""", Line("mcp__db__query", query));
        Assert.Equal("mcp__x__ping", Line("mcp__x__ping", new Dictionary<string, object?>()));
    }

    [Fact]
    public void ChatActivityNamesTheFilterOrFileOperation()
    {
        var requests = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            """{"requests_only":true,"after_id":12}""", TestJson.Options)!;
        Assert.Equal("ChatRead requests_only=true after_id 12", Line("ChatRead", requests));
        Assert.Equal("ChatRead after_id 0", Line("ChatRead", new Dictionary<string, object?> { ["requests_only"] = false }));
        Assert.Equal("ChatRead claims_offset 0", Line("ChatRead", new Dictionary<string, object?> { ["claims_offset"] = 0, ["after_id"] = 17 }));
        Assert.Equal("ChatRead claims_offset 50", Line("ChatRead", new Dictionary<string, object?> { ["claims_offset"] = 50 }));

        var file = new Dictionary<string, object?> { ["path"] = "src/file name.cs" };
        Assert.Equal("ChatPost [no message] [missing file_action] src/file name.cs", Line("ChatPost", file));
        file["file_action"] = "claim";
        Assert.Equal("ChatPost [no message] claim src/file name.cs", Line("ChatPost", file));
        file["file_action"] = "release";
        Assert.Equal("ChatPost [no message] release src/file name.cs", Line("ChatPost", file));
        file["file_action"] = "transfer";
        file["to"] = "@agent-2";
        Assert.Equal("ChatPost [no message] transfer src/file name.cs to @agent-2", Line("ChatPost", file));
    }

    [Fact]
    public void IssueAttemptsAndReadsShowTheirActionAndFullId()
    {
        Assert.Equal("ChatPost [issue open] finding", Line("ChatPost", new Dictionary<string, object?> { ["issue_action"] = "open", ["text"] = "finding" }));
        Assert.Equal("ChatPost [issue #12 assign] assignee=self investigating", Line("ChatPost", new Dictionary<string, object?>
        {
            ["issue_action"] = "assign", ["issue_id"] = 12, ["assignee"] = "self", ["text"] = "investigating\nprivate"
        }));
        Assert.Equal("ChatRead issue_id 4294967296", Line("ChatRead", new Dictionary<string, object?> { ["issue_id"] = 4294967296L }));
        Assert.Equal("ChatRead issues=open after_id 4294967296", Line("ChatRead", new Dictionary<string, object?> { ["issues"] = "open", ["after_id"] = 4294967296L }));
    }

    [Fact]
    public void VerifyShowsActionAndReceiptWithoutFiltersOrAppendedContext()
    {
        Assert.Equal("Verify build", Line("Verify", new Dictionary<string, object?> { ["action"] = "build" }));
        _terminal.Activity.Clear();
        var renderer = Renderer();
        var call = Call("Verify", new Dictionary<string, object?> { ["filters"] = new[] { "private" }, ["action"] = "test", ["follow_edits"] = true });
        renderer.Started(Started(call));
        renderer.Completed(Completed(call, "passed T1\nprivate"));
        Assert.Equal(["Verify test filters=1 follow_edits=true\n", "  passed T1\n"], _terminal.Activity);
    }

    [Fact]
    public void AcpReplaysVerifyAsExecuteWithoutArgumentsOrFailureDetails()
    {
        var updates = new List<AcpSessionUpdate>();
        var terminal = new AcpTerminal(updates.Add);
        terminal.Bind("s");
        terminal.Replay([
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("id", "Verify", new Dictionary<string, object?> { ["filters"] = new[] { "private" } })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("id", "error: failed T1\nprivate")])
        ], CancellationToken.None);
        Assert.Collection(updates,
            start => Assert.Equal(new AcpToolCall("id", "Verify", "execute"), Assert.IsType<AcpToolCall>(start.Update)),
            finish => Assert.Equal("Tool blocked, skipped or failed.", Assert.Single(Assert.IsType<AcpToolUpdate>(finish.Update).Content).Content.Text));
    }

    [Fact]
    public void ChatPostShowsTheReceiptButNotTheChatDeliveryOrHookContextAppendedToIt()
    {
        var renderer = Renderer();
        var call = Call("ChatPost", new Dictionary<string, object?> { ["text"] = "ready" });
        renderer.Started(Started(call));
        renderer.Completed(Completed(call, "posted message #7 as main; it is stored, not yet read.\nprivate context"));
        Assert.Equal(["ChatPost ready\n", "  posted message #7 as main; it is stored, not yet read.\n"], _terminal.Activity);
    }

    [Theory]
    [InlineData("Bash", 40, false)]
    [InlineData("Zsh", 10, true)]
    [InlineData("PowerShell", 1, true)]
    public void ShellCallsKeepEveryLineAndLetTheTerminalWrapWithoutSplittingUnicode(string tool, int width, bool color)
    {
        var renderer = Renderer(width);
        _terminal.UseColor = color;
        var longText = new string('a', 200) + "語😀e\u0301";
        var command = $"echo {longText}\r\n\r\n  echo \u001b[31mred\u202e\u0007\recho {longText}\n";
        var call = Call(tool, new Dictionary<string, object?> { ["command"] = JsonSerializer.SerializeToElement(command, TestJson.Options) });
        renderer.Started(Started(call));
        renderer.Completed(Completed(call, "ok"));

        var name = color ? $"\u001b[38;5;208m{tool}\u001b[0m" : tool;
        Assert.Equal($"{name} echo {longText}\n\n    echo _[31mred__\n  echo {longText}\n", Assert.Single(_terminal.Activity));
    }

    [Fact]
    public void ShellCallsPreserveTabsAndBlankLinesButNotTerminalEscapes()
    {
        Assert.Equal("Bash\n  \tprintf 'a\tb'\n  \t_[0m", Line("Bash", new Dictionary<string, object?> { ["command"] = "\n\tprintf 'a\tb'\n\t\u001b[0m" }));
        Assert.Equal("PowerShell", Line("PowerShell", new Dictionary<string, object?>()));
    }

    [Fact]
    public void ShellCallsWithoutAStartStillShowTheWholeCommandButFitTheOutcome()
    {
        var renderer = Renderer(width: 14);
        var call = Call("PowerShell", new Dictionary<string, object?> { ["command"] = "Get-ChildItem src\nGet-Date" });
        renderer.Completed(Completed(call, "error: invalid timeout", ToolCallOutcome.Failed, started: false));
        Assert.Equal("PowerShell Get-ChildItem src\n  Get-Date\n  error: inva…\n", Assert.Single(_terminal.Activity));
    }

    [Fact]
    public void ControlsBecomeUnderscores_AndLinesAreCutByColumnsWithoutSplittingClustersOrWideCharacters()
    {
        Assert.Equal("Grep a_b_c d", Line("Grep", new Dictionary<string, object?> { ["pattern"] = "a\u001bb\u202Ec\nd" }));

        // A surrogate pair, a wide character and a letter with its marks are kept or dropped whole; an odd budget
        // leaves a column empty instead of half a wide character.
        var emoji = new Dictionary<string, object?> { ["pattern"] = "\U0001F600yz" };
        Assert.Equal("Grep …", Line("Grep", emoji, width: 7));
        Assert.Equal("Grep \U0001F600…", Line("Grep", emoji, width: 8));
        var wide = new Dictionary<string, object?> { ["pattern"] = new string('語', 30) };
        Assert.Equal("Grep " + new string('語', 7) + "…", Line("Grep", wide, width: 20));
        Assert.Equal("Grep " + new string('語', 7) + "…", Line("Grep", wide, width: 21));
        var marked = new Dictionary<string, object?> { ["pattern"] = "ab日\u0301xyz" };
        Assert.Equal("Grep ab…", Line("Grep", marked, width: 9));
        Assert.Equal("Grep ab日\u0301…", Line("Grep", marked, width: 10));
        var letter = new Dictionary<string, object?> { ["pattern"] = "abe\u0301\u0302xyz" };
        Assert.Equal("Grep ab…", Line("Grep", letter, width: 8));
        Assert.Equal("Grep abe\u0301\u0302…", Line("Grep", letter, width: 9));

        // Outcome lines are made safe and cut the same way.
        _terminal.Activity.Clear();
        var renderer = Renderer(width: 20);
        var call = Call("Read", new Dictionary<string, object?> { ["file_path"] = "x" });
        renderer.Completed(Completed(call, "error: \u001b[31mred and a long tail", ToolCallOutcome.Failed, started: false));
        renderer.Completed(Completed(call, "error: " + new string('語', 20), ToolCallOutcome.Failed, started: false));
        Assert.Equal(["Read x\n  error: _[31mred a…\n", "Read x\n  error: " + new string('語', 5) + "…\n"], _terminal.Activity);
    }

    [Fact]
    public void AFileChangeShowsItsDiffUnderItsLine_AtMostSixteenLines_NoneWhenUnchangedOrOverTheBudget()
    {
        string before = Numbered(10);
        Assert.Equal(["Edit a.txt\n", "  @@ -1,7 +1,7 @@\n   1\n   2\n   3\n  -4\n  +four\n   5\n   6\n   7\n"],
            Change("Edit", "a.txt", new ToolFileChange("a", before, before.Replace("4\n", "four\n"))));
        Assert.Equal(["Delete old.txt\n", "  @@ -1,2 +0,0 @@\n  -l1\n  -l2\n"],
            Change("Delete", "old.txt", new ToolFileChange("old", "l1\nl2\n", string.Empty)));

        // A new file of 20 lines shows its first 15 and a line for the 5 more.
        string[] lines = Change("Write", "n.txt", new ToolFileChange("n", null, Numbered(20, "l")))[1].TrimEnd('\n').Split('\n');
        Assert.Equal(17, lines.Length);
        Assert.Equal("  @@ -0,0 +1,20 @@", lines[0]);
        Assert.Equal("  +l15", lines[15]);
        Assert.StartsWith("  … 5 more", lines[16]);

        Assert.Equal(["Write a.txt\n"], Change("Write", "a.txt", new ToolFileChange("a", "x\n", "x\n")));
        // Together the two texts have more lines than the diff takes.
        string many = Numbered(20_001);
        Assert.Equal(["Edit many.txt\n"], Change("Edit", "many.txt", new ToolFileChange("many", many, many.Replace("\n4\n", "\nfour\n"))));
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
        renderer.WriteStatus("Agent 1: started: x (profile 'p')");
        renderer.WriteProgress(child, "Agent 1: 1 tool call");
        renderer.WriteProgress(child, "Agent 1: 2 tool calls");
        renderer.WriteProgress(child, "Agent 1: 3 tool calls");
        renderer.WriteStatus("Agent 1: completed (3 tool calls)", child);
        Assert.Equal([
            "err:Agent 1: started: x (profile 'p')", "err:Agent 1: 1 tool call", "replace:Agent 1: 2 tool calls",
            "replace:Agent 1: 3 tool calls", "replace:Agent 1: completed (3 tool calls)"], _terminal.Writes);
    }

    [Fact]
    public void InterleavedChildrenNeverRewriteEachOthersLines()
    {
        var renderer = RewritableRenderer();
        var a = new object();
        var b = new object();
        renderer.WriteProgress(a, "Agent 1: 1 tool call");
        renderer.WriteProgress(b, "Agent 2: 1 tool call");
        renderer.WriteProgress(a, "Agent 1: 2 tool calls");
        renderer.WriteStatus("Agent 2: completed (1 tool call)", b);
        renderer.WriteStatus("Agent 1: completed (2 tool calls)", a);
        Assert.Equal([
            "err:Agent 1: 1 tool call", "err:Agent 2: 1 tool call", "err:Agent 1: 2 tool calls",
            "err:Agent 2: completed (1 tool call)", "err:Agent 1: completed (2 tool calls)"], _terminal.Writes);
    }

    [Fact]
    public void NonRewritableTerminalGetsNoProgressLinesAndAPlainFinishLine()
    {
        var renderer = Renderer();
        var child = new object();
        renderer.WriteStatus("Agent 1: started: x (profile 'p')");
        renderer.WriteProgress(child, "Agent 1: 1 tool call");
        renderer.WriteStatus("Agent 1: completed (1 tool call)", child);
        Assert.Equal(["err:Agent 1: started: x (profile 'p')", "err:Agent 1: completed (1 tool call)"], _terminal.Writes);
    }

    private sealed class RecordingTerminal : ITerminal
    {
        public int TerminalWidth = 80;
        public bool Rewritable;
        public bool UseColor { get; set; }
        public bool CanReplaceErrorLine => Rewritable;
        public void ReplaceErrorLine(string line) => Writes.Add("replace:" + line);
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
        public void WriteError(string error) => Writes.Add("err:" + error);
        public IDisposable RegisterTurnCancellation(CancellationTokenSource cts) => new Scope();
        private sealed class Scope : IDisposable { public void Dispose() { } }
    }
}
