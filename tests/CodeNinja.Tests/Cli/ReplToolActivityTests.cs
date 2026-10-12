using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Tools;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR21 through the REPL: tool lines, outcomes and diffs on the terminal, never in the transcript (NFR18).
/// </summary>
public sealed class ReplToolActivityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-activity-repl-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplToolActivityTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class ScriptedHandler(params string[][] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int index;
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Bodies)
            {
                Bodies.Add(body);
                index = Bodies.Count - 1;
            }
            var chunks = index < responses.Length ? responses[index] : [Content("extra")];
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class HookExecutor(Func<string, HookProcessOutput> execute) : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default) => Task.FromResult(execute(command));
    }

    private static string Content(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });

    private static string ToolCall(string id, string name, object arguments) => Batch((id, name, arguments));

    private static string Batch(params (string Id, string Name, object Arguments)[] calls) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = calls.Select((call, index) => new
                        {
                            index, id = call.Id, type = "function",
                            function = new { name = call.Name, arguments = JsonSerializer.Serialize(call.Arguments) }
                        }).ToArray()
                    },
                    finish_reason = "tool_calls"
                }
            }
        });

    private static Settings CreateSettings(HookSettings? hooks = null) => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm")
        },
        Tools: new ToolSettings(MaxIterations: 10),
        Hooks: hooks,
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(Func<Profile, IChatClient> clients, ITerminal terminal, AgentMode mode, Settings? settings = null,
        IHookProcessExecutor? executor = null, DisplayReadBudget? displayReads = null)
    {
        settings ??= CreateSettings();
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], terminal, new ReplOptions { ClientFactory = clients, SessionFolder = Sessions,
            ProfileName = "p", InitialMode = mode, HookExecutor = executor,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config"),
            DisplayReads = displayReads });
    }

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, ITerminal terminal, AgentMode mode, Settings? settings = null,
        IHookProcessExecutor? executor = null, DisplayReadBudget? displayReads = null) =>
        await CreateReplAsync(p => new ChatCompletionsClient(new HttpClient(handler), p), terminal, mode, settings, executor, displayReads);

    private ConsoleTerminal Interactive(string input) => new(new StringReader(input), _stdout, _stderr, width: 200);

    // A real terminal echoes the typed prompt and its Enter, so the line after the prompt starts a new screen line; the
    // captured stdout has no echo, so the prompt is dropped here.
    private static string[] Lines(StringWriter writer) =>
        writer.ToString().Replace("\r\n", "\n").Split('\n')
            .Select(Prompts.StripOne).ToArray();

    /// <summary>Asserts that <paramref name="expected"/> appear in <paramref name="lines"/> as consecutive lines.</summary>
    private static void AssertConsecutive(string[] lines, params string[] expected)
    {
        for (int i = 0; i + expected.Length <= lines.Length; i++)
        {
            if (lines.Skip(i).Take(expected.Length).SequenceEqual(expected)) return;
        }
        Assert.Fail("Lines not found in order:\n" + string.Join("\n", expected) + "\n--- in ---\n" + string.Join("\n", lines));
    }

    private string WriteFile(string relative, string text)
    {
        string path = Path.Combine(Project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>
    /// One edit-mode turn that reads, greps, runs a two-line command and edits; returns the expected tool results by call id.
    /// </summary>
    private async Task<(ScriptedHandler Handler, Dictionary<string, string> Expected, string SessionFile)> RunEditTurnAsync()
    {
        string file = WriteFile(Path.Combine("src", "a.txt"), "one\ntwo\nthree\n");
        var handler = new ScriptedHandler(
            [Content("Looking."), ToolCall("c1", "Read", new { file_path = file })],
            [ToolCall("c2", "Grep", new { pattern = "two" })],
            [ToolCall("c3", "Bash", new { command = "  echo hi\necho there" })],
            [ToolCall("c4", "Edit", new { file_path = file, old_string = "two", new_string = "TWO" })],
            [Content("Done.")]);
        await using var repl = await CreateReplAsync(handler, Interactive("fix it\n/exit\n"), AgentMode.Edit);

        // The tools' own results, from the same tool instances on the same files, before the turn changes anything.
        async Task<string> Run(string name, object arguments)
        {
            var function = (AIFunction)repl.Tools.Single(t => t.Name == name);
            var args = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))!;
            return (string)(await function.InvokeAsync(new AIFunctionArguments(args)))!;
        }
        var expected = new Dictionary<string, string>
        {
            ["c1"] = await Run("Read", new { file_path = file }),
            ["c2"] = await Run("Grep", new { pattern = "two" }),
            ["c3"] = "hi\nthere\nexit code: 0",
            ["c4"] = $"The file {file} has been updated (1 replacement)."
        };

        Assert.Equal(0, await repl.RunAsync());
        Assert.Equal("one\nTWO\nthree\n", File.ReadAllText(file));
        return (handler, expected, repl.SessionFilePath);
    }

    [Fact]
    public async Task InteractiveEditTurnShowsEachCallInOrderAndTheEditsDiff()
    {
        await RunEditTurnAsync();

        var lines = Lines(_stdout);
        // The streamed text ends its own line before the first tool line.
        Assert.EndsWith("Looking.", lines[Array.IndexOf(lines, "Read src/a.txt") - 1]);
        var activity = lines.Where(line => Regex.IsMatch(line, "^(Read|Grep|Bash|Edit) |^  ")).ToArray();
        Assert.Equal(
            ["Read src/a.txt", "Grep two", "Bash echo hi", "Edit src/a.txt",
             "  @@ -1,3 +1,3 @@", "   one", "  -two", "  +TWO", "   three"],
            activity);
        AssertConsecutive(lines, "Edit src/a.txt", "  @@ -1,3 +1,3 @@", "   one", "  -two", "  +TWO", "   three");
        Assert.DoesNotContain("Read ", _stderr.ToString());
    }

    [Fact]
    public async Task ToolResultsAndRequestsCarryNoDisplayText()
    {
        var (handler, expected, sessionFile) = await RunEditTurnAsync();

        // The follow-up request after the edit carries every result exactly as the tool returned it.
        using var last = JsonDocument.Parse(handler.Bodies[^1]);
        var sent = last.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "tool")
            .ToDictionary(m => m.GetProperty("tool_call_id").GetString()!, m => m.GetProperty("content").GetString()!);
        Assert.Equal(expected, sent);

        // So does the session file.
        var (store, loaded) = SessionStore.Open(sessionFile);
        Dictionary<string, string> stored;
        using (store)
        {
            stored = loaded.Units.SelectMany(unit => unit.Messages)
                .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
                .ToDictionary(result => result.CallId,
                    result => result.Result is JsonElement element ? element.GetString()! : (string)result.Result!);
        }
        Assert.Equal(expected, stored);

        string[] display = ["Read src/a.txt", "Grep two", "Bash echo hi", "Edit src/a.txt", "@@ -1,3 +1,3 @@", "  -two", "  +TWO"];
        foreach (string text in handler.Bodies.Append(File.ReadAllText(sessionFile)))
        {
            string decoded = JsonDecoded(text);
            Assert.All(display, shown => Assert.DoesNotContain(shown, decoded));
        }
    }

    /// <summary>The text of every JSON string in each line of <paramref name="jsonLines"/>, so escapes cannot hide a match.</summary>
    private static string JsonDecoded(string jsonLines)
    {
        var builder = new StringBuilder();
        void Walk(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String: builder.Append(element.GetString()).Append((char)1); break;
                case JsonValueKind.Object: foreach (var p in element.EnumerateObject()) Walk(p.Value); break;
                case JsonValueKind.Array: foreach (var item in element.EnumerateArray()) Walk(item); break;
            }
        }
        foreach (string line in jsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            Walk(doc.RootElement);
        }
        return builder.ToString();
    }

    [Fact]
    public async Task OneShotRunWritesToolActivityToStderrAndOnlyTheAnswerToStdout()
    {
        string file = WriteFile("a.txt", "x\n");
        var handler = new ScriptedHandler(
            [ToolCall("c1", "Read", new { file_path = file })],
            [ToolCall("c2", "Edit", new { file_path = file, old_string = "x", new_string = "y" })],
            [Content("All done.")]);
        using var terminal = new OneShotTerminal(_stdout, _stderr);
        await using var repl = await CreateReplAsync(handler, terminal, AgentMode.Edit);

        Assert.Equal(0, await repl.RunOneShotAsync("go"));

        Assert.Equal("All done." + Environment.NewLine, _stdout.ToString());
        Assert.Equal(["Read a.txt", "Edit a.txt", "  @@ -1 +1 @@", "  -x", "  +y", ""], Lines(_stderr));
    }

    [Fact]
    public async Task AskModeWriteShowsTheGateBlock()
    {
        string file = Path.Combine(Project, "a.txt");
        var handler = new ScriptedHandler([ToolCall("c1", "Write", new { file_path = file, content = "x" })], [Content("ok")]);
        await using var repl = await CreateReplAsync(handler, Interactive("go\n/exit\n"), AgentMode.Ask);

        await repl.RunAsync();

        AssertConsecutive(Lines(_stdout), "Write a.txt", "  blocked by mode gate: not available in ask mode");
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task ToolErrorShowsTheErrorLine()
    {
        string missing = Path.Combine(Project, "nope.txt");
        var handler = new ScriptedHandler([ToolCall("c1", "Read", new { file_path = missing })], [Content("ok")]);
        await using var repl = await CreateReplAsync(handler, Interactive("go\n/exit\n"), AgentMode.Ask);

        await repl.RunAsync();

        AssertConsecutive(Lines(_stdout), "Read nope.txt", $"  error: file not found: {missing}");
    }

    [Fact]
    public async Task PreToolUseRewriteIsShownAndABlockShowsItsFirstReasonLine()
    {
        string a = WriteFile("a.cs", "class A {}\n");
        string b = WriteFile("b.cs", "class B {}\n");
        var hooks = new HookSettings(PreToolUse: [new("Read", [new(Command: "rewrite")]), new("Bash", [new(Command: "deny")])]);
        var executor = new HookExecutor(command => command == "rewrite"
            ? new HookProcessOutput(0, JsonSerializer.Serialize(new { hookSpecificOutput = new { updatedInput = new { file_path = b } } }), "", false, TimeSpan.Zero)
            : new HookProcessOutput(2, "", "no\nmore", false, TimeSpan.Zero));
        var handler = new ScriptedHandler(
            [ToolCall("c1", "Read", new { file_path = a })],
            [ToolCall("c2", "Bash", new { command = "rm x" })],
            [Content("ok")]);
        await using var repl = await CreateReplAsync(handler, Interactive("go\n/exit\n"), AgentMode.Edit, CreateSettings(hooks), executor);

        await repl.RunAsync();

        var lines = Lines(_stdout);
        Assert.Contains("Read b.cs", lines);
        Assert.DoesNotContain("Read a.cs", lines);
        AssertConsecutive(lines, "Bash rm x", "  blocked by hook: no");
    }

    [Fact]
    public async Task EditDiffSitsUnderItsOwnLineInAConcurrentBatch()
    {
        string a = WriteFile("a.txt", "old\n");
        WriteFile("b.txt", "b\n");
        var handler = new ScriptedHandler(
            [Batch(("c1", "Edit", new { file_path = a, old_string = "old", new_string = "new" }),
                ("c2", "Read", new { file_path = Path.Combine(Project, "b.txt") }))],
            [Content("ok")]);
        await using var repl = await CreateReplAsync(handler, Interactive("go\n/exit\n"), AgentMode.Edit);

        await repl.RunAsync();

        var lines = Lines(_stdout);
        Assert.Contains("Read b.txt", lines);
        AssertConsecutive(lines, "Edit a.txt", "  @@ -1 +1 @@", "  -old", "  +new");
    }

    /// <summary>The <c>tool</c> messages of a request body, by call id.</summary>
    private static Dictionary<string, string> ToolResults(string body)
    {
        using var request = JsonDocument.Parse(body);
        return request.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "tool")
            .ToDictionary(m => m.GetProperty("tool_call_id").GetString()!, m => m.GetProperty("content").GetString()!);
    }

    // DW-168: a target over the display byte cap, or a change over the diff budget, prints its line and no diff, and the
    // edits themselves are unchanged.
    [Fact]
    public async Task LargeTargetsPrintTheirLineWithoutADiffAndTheirEditsAreUnchanged()
    {
        // 1.2 MiB of two-byte characters: over the byte cap, but within UnifiedDiff's character and line budgets, so only
        // the byte cap keeps its diff out.
        string bigTail = new string('é', (int)(DisplayReadBudget.DefaultMaxBytes * 0.6)) + "\n";
        string big = WriteFile("big.txt", "target\n" + bigTail);
        Assert.True(new FileInfo(big).Length > DisplayReadBudget.DefaultMaxBytes);
        Assert.True(2 * ("target\n" + bigTail).Length < UnifiedDiff.MaxInputChars);
        string manyText = string.Concat(Enumerable.Range(1, 25_000).Select(i => $"line {i:D5}\n"));
        Assert.True(manyText.Length < DisplayReadBudget.DefaultMaxBytes);
        string many = WriteFile("many.txt", manyText);
        string small = WriteFile("small.txt", "one\ntwo\nthree\n");
        var handler = new ScriptedHandler(
            [Batch(("e1", "Edit", new { file_path = big, old_string = "target", new_string = "TARGET" }),
                ("e2", "Edit", new { file_path = many, old_string = "line 12345", new_string = "LINE 12345" }),
                ("e3", "Edit", new { file_path = small, old_string = "two", new_string = "TWO" }))],
            [Content("Done.")]);
        await using var repl = await CreateReplAsync(handler, Interactive("edit them\n/exit\n"), AgentMode.Edit);

        Assert.Equal(0, await repl.RunAsync());

        var activity = Lines(_stdout).Where(line => Regex.IsMatch(line, "^Edit |^  ")).ToArray();
        Assert.Equal(
            ["Edit big.txt", "Edit many.txt", "Edit small.txt", "  @@ -1,3 +1,3 @@", "   one", "  -two", "  +TWO", "   three"],
            activity);
        Assert.Equal("TARGET\n" + bigTail, File.ReadAllText(big));
        Assert.Equal(manyText.Replace("line 12345", "LINE 12345", StringComparison.Ordinal), File.ReadAllText(many));
        Assert.Equal("one\nTWO\nthree\n", File.ReadAllText(small));
        Assert.Equal(new Dictionary<string, string>
            {
                ["e1"] = $"The file {big} has been updated (1 replacement).",
                ["e2"] = $"The file {many} has been updated (1 replacement).",
                ["e3"] = $"The file {small} has been updated (1 replacement)."
            },
            ToolResults(handler.Bodies[1]));
    }

    // DW-168: a Write to a FIFO waits out the budget's 5 s display read, which its own write then releases, and the
    // turn goes on. DW-180: the budget is this test's own, so the wait takes no slot of DisplayReadBudget.Shared, which
    // the tests running in parallel need for their live diffs.
    [Fact]
    public async Task WriteToAFifoStillRunsAndALaterEditShowsItsDiff()
    {
        if (OperatingSystem.IsWindows()) return;
        string fifo = await TestFifo.CreateAsync(Path.Combine(Project, "pipe.txt"));
        string small = WriteFile("small.txt", "one\ntwo\nthree\n");
        var handler = new ScriptedHandler(
            [ToolCall("w1", "Write", new { file_path = fifo, content = "through the pipe\n" })],
            [ToolCall("e1", "Edit", new { file_path = small, old_string = "two", new_string = "TWO" })],
            [Content("Done.")]);
        var budget = new DisplayReadBudget();
        await using var repl = await CreateReplAsync(handler, Interactive("go\n/exit\n"), AgentMode.Edit, displayReads: budget);

        Assert.Equal(0, await repl.RunAsync().WaitAsync(TimeSpan.FromSeconds(60)));

        var activity = Lines(_stdout).Where(line => Regex.IsMatch(line, "^(Write|Edit) |^  ")).ToArray();
        Assert.Equal(["Write pipe.txt", "Edit small.txt", "  @@ -1,3 +1,3 @@", "   one", "  -two", "  +TWO", "   three"], activity);
        Assert.Equal("one\nTWO\nthree\n", File.ReadAllText(small));
        Assert.Equal($"The file {fifo} has been updated successfully.", ToolResults(handler.Bodies[1])["w1"]);
        Assert.Equal($"The file {small} has been updated (1 replacement).", ToolResults(handler.Bodies[2])["e1"]);
        // The write released the abandoned read, which gives its slot back.
        await TestFifo.WaitForOutstandingAsync(budget, 0);
    }

    // DW-180: the budget given to the REPL is the one its tool invoker reads within. One with no slots refuses every
    // display read, so the Edit runs and prints its line, with no diff under it.
    [Fact]
    public async Task ReplGivenABudgetWithNoSlotsRunsTheEditAndPrintsItsLineWithoutADiff()
    {
        string small = WriteFile("small.txt", "one\ntwo\nthree\n");
        var handler = new ScriptedHandler(
            [ToolCall("e1", "Edit", new { file_path = small, old_string = "two", new_string = "TWO" })],
            [Content("Done.")]);
        await using var repl = await CreateReplAsync(handler, Interactive("go\n/exit\n"), AgentMode.Edit,
            displayReads: new DisplayReadBudget(maxOutstanding: 0));

        Assert.Equal(0, await repl.RunAsync().WaitAsync(TimeSpan.FromSeconds(60)));

        var activity = Lines(_stdout).Where(line => Regex.IsMatch(line, "^Edit |^  ")).ToArray();
        Assert.Equal(["Edit small.txt"], activity);
        Assert.Equal("one\nTWO\nthree\n", File.ReadAllText(small));
        Assert.Equal($"The file {small} has been updated (1 replacement).", ToolResults(handler.Bodies[1])["e1"]);
    }

    [Fact]
    public async Task ResumedSessionStillShowsToolLines()
    {
        string id;
        await using (var first = await CreateReplAsync(new ScriptedHandler([Content("a")]), Interactive("hi\n/exit\n"), AgentMode.Ask))
        {
            await first.RunAsync();
            id = first.Session.SessionId;
        }

        string file = WriteFile("r.txt", "r\n");
        var stdout = new StringWriter();
        var handler = new ScriptedHandler([ToolCall("c1", "Read", new { file_path = file })], [Content("ok")]);
        await using var resumed = await CreateReplAsync(handler, new ConsoleTerminal(new StringReader("go\n/exit\n"), stdout, new StringWriter()), AgentMode.Ask);
        Assert.True(await resumed.ResumeAsync(id, profileOverride: null));
        await resumed.RunAsync();

        Assert.Contains("Read r.txt", Lines(stdout));
    }

    [Fact]
    public async Task ParallelChildrenKeepTheirStatusLinesAndEveryStderrLineIsWhole()
    {
        WriteFile("map.txt", "m\n");
        string Child(string id) => Batch((id, "Glob", new { pattern = "*" }));
        var parent = new ScriptedHandler(
            [Batch(("spawn-a", "Agent", new { description = "inspect a", prompt = "task a" }),
                ("spawn-b", "Agent", new { description = "inspect b", prompt = "task b" }),
                ("read", "Read", new { file_path = Path.Combine(Project, "map.txt") }))],
            [Content("root answer")]);
        var children = new Queue<ScriptedHandler>([
            new ScriptedHandler([Child("g1")], [Content("child final")]),
            new ScriptedHandler([Child("g2")], [Content("child final")])]);
        var handlers = new Queue<ScriptedHandler>([parent]);
        IChatClient Clients(Profile profile)
        {
            lock (handlers)
            {
                var handler = handlers.Count > 0 ? handlers.Dequeue() : children.Dequeue();
                return new ChatCompletionsClient(new HttpClient(handler), profile);
            }
        }
        using var terminal = new OneShotTerminal(_stdout, _stderr);
        await using var repl = await CreateReplAsync(Clients, terminal, AgentMode.Ask);

        Assert.Equal(0, await repl.RunOneShotAsync("go"));

        Assert.Equal("root answer" + Environment.NewLine, _stdout.ToString());
        string parentId = Regex.Escape(repl.Session.SessionId);
        var lines = Lines(_stderr).Where(line => line.Length > 0).ToArray();
        var known = new Regex(
            $"^(Agent inspect [ab]|Read map\\.txt|Agent {parentId}\\.[12]: (started: inspect [ab] \\(profile 'p'\\)|completed \\(1 tool call\\)))$");
        Assert.All(lines, line =>
        {
            Assert.Matches(known, line);
            McpSettingsTestsSafe(line);
        });
        Assert.Single(lines, "Agent inspect a");
        Assert.Single(lines, "Agent inspect b");
        Assert.Single(lines, "Read map.txt");
        foreach (string child in new[] { "1", "2" })
        {
            string prefix = $"Agent {repl.Session.SessionId}.{child}: ";
            var own = lines.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Select(line => line[prefix.Length..]).ToArray();
            // stderr is a test writer, which cannot be rewritten, so no count line is written.
            Assert.Equal(2, own.Length);
            Assert.Matches("^started: inspect [ab] \\(profile 'p'\\)$", own[0]);
            Assert.Equal("completed (1 tool call)", own[1]);
        }
        // A child's own tool calls are not shown.
        Assert.DoesNotContain(lines, line => line.StartsWith("Glob", StringComparison.Ordinal));
    }

    private static void McpSettingsTestsSafe(string line) => CodeNinja.Tests.Config.McpSettingsTests.AssertSafeLabelText(line);
}
