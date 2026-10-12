using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Story 13.1 through the REPL: a model that repeats the same tool call is stopped at the profile's <c>loopLimit</c>.
/// </summary>
public sealed class ReplLoopStopTests : IDisposable
{
    private const string Stopped3 =
        "tool call blocked: this exact call (same tool, same arguments) already ran 3 times in a row with no change, so it was not run again. Try a different approach.";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-loop-repl-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string FilePath => Path.Combine(Project, "a.txt");

    public ReplLoopStopTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(FilePath, "one\n");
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

    private string[] ReadCall(string id) => [ToolCall(id, "Read", new { file_path = FilePath })];

    private static Profile TestProfile(int? loopLimit) =>
        new(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm", LoopLimit: loopLimit);

    private static Settings CreateSettings(int maxIterations = 10) => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = TestProfile(3),
            ["q"] = TestProfile(2),
            ["none"] = TestProfile(null)
        },
        Tools: new ToolSettings(MaxIterations: maxIterations),
        // Hermetic: an empty key keeps the default Jev router offline even when TYPESAFE_API_KEY is set.
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, string input, AgentMode mode = AgentMode.Ask, Settings? settings = null,
        string profileName = "p")
    {
        settings ??= CreateSettings();
        return await Repl.CreateAsync(Project, settings, settings.Profiles![profileName], new ConsoleTerminal(new StringReader(input), _stdout, _stderr, width: 200),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions,
            ProfileName = profileName, InitialMode = mode,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config") });
    }

    private static string[] Lines(StringWriter writer) =>
        writer.ToString().Replace("\r\n", "\n").Split('\n')
            .Select(Prompts.StripOne).ToArray();

    private static void AssertConsecutive(string[] lines, params string[] expected)
    {
        for (int i = 0; i + expected.Length <= lines.Length; i++)
        {
            if (lines.Skip(i).Take(expected.Length).SequenceEqual(expected)) return;
        }
        Assert.Fail("Lines not found in order:\n" + string.Join("\n", expected) + "\n--- in ---\n" + string.Join("\n", lines));
    }

    private static JsonElement[] LoopLines(string logPath) => !File.Exists(logPath)
        ? []
        : File.ReadLines(logPath).Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(line => line.GetProperty("kind").GetString() == "loop").ToArray();

    private string LogPath(string sessionId) => Path.Combine(Sessions, sessionId + ".log.jsonl");

    /// <summary>The tool results the request carries, by call id.</summary>
    private static Dictionary<string, string> ToolResults(string body)
    {
        using var request = JsonDocument.Parse(body);
        return request.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "tool")
            .ToDictionary(m => m.GetProperty("tool_call_id").GetString()!, m => m.GetProperty("content").GetString()!);
    }

    private string[] StoppedLines() => Lines(_stdout).Where(l => l.StartsWith("  stopped: ", StringComparison.Ordinal)).ToArray();

    [Fact]
    public async Task FourthIdenticalRead_IsStopped_OnTheTerminal_InTheTranscript_AndInTheSessionLog()
    {
        var handler = new ScriptedHandler(ReadCall("c1"), ReadCall("c2"), ReadCall("c3"), ReadCall("c4"), [Content("Done.")]);
        var repl = await CreateReplAsync(handler, "read it\n/exit\n");

        Assert.Equal(0, await repl.RunAsync());

        var lines = Lines(_stdout);
        Assert.Equal(4, lines.Count(l => l == "Read a.txt"));
        AssertConsecutive(lines, "Read a.txt", "  stopped: repeated 3 times");
        Assert.Equal(["  stopped: repeated 3 times"], StoppedLines());

        var sent = ToolResults(handler.Bodies[^1]);
        Assert.All(new[] { "c1", "c2", "c3" }, id => Assert.Contains("one", sent[id]));
        Assert.Equal(Stopped3, sent["c4"]);
        // The committed transcript carries the same result.
        var results = repl.Session.Transcript.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToDictionary(r => r.CallId);
        Assert.Equal(Stopped3, results["c4"].Result?.ToString());
        await repl.DisposeAsync();
        Assert.Contains(JsonSerializer.Serialize(Stopped3), File.ReadAllText(repl.SessionFilePath));

        var loop = Assert.Single(LoopLines(LogPath(repl.Session.SessionId)));
        Assert.Equal("Read", loop.GetProperty("tool").GetString());
        Assert.Equal(4, loop.GetProperty("count").GetInt32());
        Assert.Equal(3, loop.GetProperty("limit").GetInt32());
        Assert.Equal("p", loop.GetProperty("profile").GetString());
    }

    [Fact]
    public async Task KeepsRepeating_EveryRepeatIsStopped_AndMaxIterationsStillEndsTheTurn()
    {
        var handler = new ScriptedHandler(Enumerable.Range(1, 20).Select(i => ReadCall("c" + i)).ToArray());
        await using var repl = await CreateReplAsync(handler, "read it\n/exit\n", settings: CreateSettings(maxIterations: 6));

        await repl.RunAsync();

        // Six rounds of calls reach the choke point; the turn ends at tools.maxIterations, not at the stop: the request
        // after the sixth round offers no tools.
        Assert.Equal(6, handler.Bodies.Count(body => body.Contains("\"tools\":", StringComparison.Ordinal)));
        Assert.DoesNotContain("\"tools\":", handler.Bodies[6], StringComparison.Ordinal);
        Assert.Equal(6, Lines(_stdout).Count(l => l == "Read a.txt"));
        Assert.Equal(3, StoppedLines().Length);
        Assert.All(StoppedLines(), line => Assert.Equal("  stopped: repeated 3 times", line));
        Assert.Equal([4, 5, 6], LoopLines(LogPath(repl.Session.SessionId)).Select(l => l.GetProperty("count").GetInt32()));
    }

    [Fact]
    public async Task AnEditInBetween_LetsTheSameCallRunAgain()
    {
        var bash = new { command = "echo hi" };
        var handler = new ScriptedHandler(
            [ToolCall("b1", "Bash", bash)], [ToolCall("b2", "Bash", bash)], [ToolCall("b3", "Bash", bash)],
            [ToolCall("e1", "Edit", new { file_path = FilePath, old_string = "one", new_string = "ONE" })],
            [ToolCall("b4", "Bash", bash)],
            [Content("Done.")]);
        await using var repl = await CreateReplAsync(handler, "test it\n/exit\n", AgentMode.Edit);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(StoppedLines());
        Assert.Equal("ONE\n", File.ReadAllText(FilePath));
        Assert.Equal("hi\nexit code: 0", ToolResults(handler.Bodies[^1])["b4"]);
        Assert.Empty(LoopLines(LogPath(repl.Session.SessionId)));
    }

    [Fact]
    public async Task ANewPrompt_ResetsTheCount()
    {
        var handler = new ScriptedHandler(ReadCall("c1"), ReadCall("c2"), ReadCall("c3"), [Content("first")],
            ReadCall("c4"), [Content("second")]);
        await using var repl = await CreateReplAsync(handler, "read it\nread it again\n/exit\n");

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(StoppedLines());
        Assert.Contains("one", ToolResults(handler.Bodies[^1])["c4"]);
    }

    [Fact]
    public async Task AProfileSwitch_AppliesTheNewProfilesLimit()
    {
        var handler = new ScriptedHandler(
            ReadCall("c1"), ReadCall("c2"), ReadCall("c3"), [Content("first")],
            ReadCall("c4"), ReadCall("c5"), ReadCall("c6"), ReadCall("c7"), [Content("second")]);
        await using var repl = await CreateReplAsync(handler, "/profile q\nread it\n/profile none\nread it again\n/exit\n");

        Assert.Equal(3, repl.ToolInvoker.LoopLimit);
        Assert.Equal(0, await repl.RunAsync());

        // On q (limit 2) the third call is stopped; on none every call runs.
        Assert.Equal(["  stopped: repeated 2 times"], StoppedLines());
        var sent = ToolResults(handler.Bodies[^1]);
        Assert.StartsWith("tool call blocked: this exact call (same tool, same arguments) already ran 2 times", sent["c3"]);
        Assert.All(new[] { "c4", "c5", "c6", "c7" }, id => Assert.Contains("one", sent[id]));
        Assert.Null(repl.ToolInvoker.LoopLimit);
        var loop = Assert.Single(LoopLines(LogPath(repl.Session.SessionId)));
        Assert.Equal(3, loop.GetProperty("count").GetInt32());
        Assert.Equal(2, loop.GetProperty("limit").GetInt32());
        Assert.Equal("q", loop.GetProperty("profile").GetString());
    }

    [Fact]
    public async Task Resume_UsesTheResumedSessionsProfileLimit()
    {
        string sessionId;
        await using (var first = await CreateReplAsync(new ScriptedHandler([Content("hello")]), "hi\n/exit\n", profileName: "q"))
        {
            Assert.Equal(0, await first.RunAsync());
            sessionId = first.Session.SessionId;
        }
        var handler = new ScriptedHandler(ReadCall("c1"), ReadCall("c2"), ReadCall("c3"), [Content("Done.")]);
        await using var repl = await CreateReplAsync(handler, $"/resume {sessionId}\nread it\n/exit\n");

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(sessionId, repl.Session.SessionId);
        Assert.Equal(2, repl.ToolInvoker.LoopLimit);
        Assert.Equal(["  stopped: repeated 2 times"], StoppedLines());
        Assert.Equal("q", Assert.Single(LoopLines(LogPath(sessionId))).GetProperty("profile").GetString());
    }

    [Fact]
    public async Task AChild_CountsAgainstItsOwnProfilesLimit_AndLogsToItsOwnLog()
    {
        var settings = CreateSettings();
        var parent = new ScriptedHandler(
            ReadCall("p1"), ReadCall("p2"), ReadCall("p3"),
            [ToolCall("spawn", "Agent", new { description = "inspect", prompt = "read a.txt", model = "q" })],
            [Content("parent done")]);
        var child = new ScriptedHandler(ReadCall("k1"), ReadCall("k2"), ReadCall("k3"), [Content("child done")]);
        var handlers = new Queue<ScriptedHandler>([parent, child]);
        await using var repl = await Repl.CreateAsync(Project, settings, settings.Profiles!["none"], new OneShotTerminal(_stdout, _stderr),
            new ReplOptions { SessionClientFactory = (profile, ids) =>
            {
                lock (handlers) return new ChatCompletionsClient(new HttpClient(handlers.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
            },
            SessionFolder = Sessions, ProfileName = "none", UserHomeOverride = Path.Combine(_root, "home"),
            XdgConfigHomeOverride = Path.Combine(_root, "config") });

        Assert.Equal(0, await repl.RunOneShotAsync("go"));

        var parentResults = ToolResults(parent.Bodies[^1]);
        Assert.All(new[] { "p1", "p2", "p3" }, id => Assert.Contains("one", parentResults[id]));
        Assert.Equal("child done", parentResults["spawn"]);
        var childResults = ToolResults(child.Bodies[^1]);
        Assert.Contains("one", childResults["k2"]);
        Assert.StartsWith("tool call blocked: this exact call (same tool, same arguments) already ran 2 times", childResults["k3"]);

        Assert.Empty(LoopLines(LogPath(repl.Session.SessionId)));
        var loop = Assert.Single(LoopLines(LogPath(repl.Session.SessionId + ".1")));
        Assert.Equal("Read", loop.GetProperty("tool").GetString());
        Assert.Equal(3, loop.GetProperty("count").GetInt32());
        Assert.Equal(2, loop.GetProperty("limit").GetInt32());
        Assert.Equal("q", loop.GetProperty("profile").GetString());
    }
}
