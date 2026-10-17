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
/// Story 13.1 through the REPL: a model that repeats the same tool call is stopped at the profile's <c>loopLimit</c>,
/// counted per prompt, per profile after a <c>/profile</c>, and per child.
/// </summary>
public sealed class ReplLoopStopTests : IDisposable
{
    // The file's content: a result holds it only when the Read ran.
    private const string Marker = "loop-stop-marker";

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
        File.WriteAllText(FilePath, Marker + "\n");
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
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }, TestJson.Options);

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
                            function = new { name = call.Name, arguments = JsonSerializer.Serialize(call.Arguments, TestJson.Options) }
                        }).ToArray()
                    },
                    finish_reason = "tool_calls"
                }
            }
        }, TestJson.Options);

    private string[] ReadCall(string id) => [ToolCall(id, "Read", new { file_path = FilePath })];

    private static Profile TestProfile(int? loopLimit) =>
        new(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm", LoopLimit: loopLimit);

    private static Settings CreateSettings() => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = TestProfile(3),
            ["q"] = TestProfile(2),
            ["none"] = TestProfile(null)
        },
        Tools: new ToolSettings(MaxIterations: 10),
        // Hermetic: an empty key keeps the default Jev router offline even when TYPESAFE_API_KEY is set.
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, string input)
    {
        var settings = CreateSettings();
        return await TestRepl.CreateAsync(Project, settings, settings.Profiles!["p"], new ConsoleTerminal(new StringReader(input), _stdout, _stderr, width: 200),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions,
            ProfileName = "p", InitialMode = AgentMode.Ask,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config") });
    }

    private static string[] Lines(StringWriter writer) =>
        writer.ToString().Replace("\r\n", "\n").Split('\n')
            .Select(Prompts.StripOne).ToArray();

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
    public async Task FourthIdenticalRead_IsStopped_OnTheTerminal_InTheTranscript_AndInTheSessionLog_AndANewPromptResetsTheCount()
    {
        var handler = new ScriptedHandler(ReadCall("c1"), ReadCall("c2"), ReadCall("c3"), ReadCall("c4"), [Content("Done.")],
            ReadCall("c5"), [Content("again")]);
        await using var repl = await CreateReplAsync(handler, "read it\nread it again\n/exit\n");

        Assert.Equal(0, await repl.RunAsync());

        var lines = Lines(_stdout);
        Assert.Equal(5, lines.Count(l => l == "Read a.txt"));
        Assert.Single(StoppedLines());
        Assert.Equal("Read a.txt", lines[Array.IndexOf(lines, StoppedLines()[0]) - 1]);

        // The fourth call never read the file; the next prompt's identical call did.
        var sent = ToolResults(handler.Bodies[^1]);
        Assert.All(new[] { "c1", "c2", "c3", "c5" }, id => Assert.Contains(Marker, sent[id]));
        Assert.DoesNotContain(Marker, sent["c4"]);
        // The committed transcript carries the same result.
        string session = SessionFiles.Single(Sessions);
        var results = SessionFiles.Transcript(session).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .ToDictionary(r => r.CallId);
        Assert.Equal(sent["c4"], results["c4"].Result?.ToString());

        var loop = Assert.Single(LoopLines(LogPath(SessionFiles.IdOf(session))));
        Assert.Equal("Read", loop.GetProperty("tool").GetString());
        Assert.Equal(4, loop.GetProperty("count").GetInt32());
        Assert.Equal(3, loop.GetProperty("limit").GetInt32());
        Assert.Equal("p", loop.GetProperty("profile").GetString());
    }

    [Fact]
    public async Task AProfileSwitch_AppliesTheNewProfilesLimit()
    {
        var handler = new ScriptedHandler(
            ReadCall("c1"), ReadCall("c2"), ReadCall("c3"), [Content("first")],
            ReadCall("c4"), ReadCall("c5"), ReadCall("c6"), ReadCall("c7"), [Content("second")]);
        await using var repl = await CreateReplAsync(handler, "/profile q\nread it\n/profile none\nread it again\n/exit\n");

        Assert.Equal(0, await repl.RunAsync());

        // On q (limit 2) the third call is stopped; on none every call runs.
        Assert.Single(StoppedLines());
        var sent = ToolResults(handler.Bodies[^1]);
        Assert.All(new[] { "c1", "c2", "c4", "c5", "c6", "c7" }, id => Assert.Contains(Marker, sent[id]));
        Assert.DoesNotContain(Marker, sent["c3"]);
        var loop = Assert.Single(LoopLines(LogPath(SessionFiles.IdOf(SessionFiles.Single(Sessions)))));
        Assert.Equal(3, loop.GetProperty("count").GetInt32());
        Assert.Equal(2, loop.GetProperty("limit").GetInt32());
        Assert.Equal("q", loop.GetProperty("profile").GetString());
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
        await using var repl = await TestRepl.CreateAsync(Project, settings, settings.Profiles!["none"], new OneShotTerminal(_stdout, _stderr),
            new ReplOptions { SessionClientFactory = (profile, ids) =>
            {
                lock (handlers) return new ChatCompletionsClient(new HttpClient(handlers.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
            },
            SessionFolder = Sessions, ProfileName = "none", UserHomeOverride = Path.Combine(_root, "home"),
            XdgConfigHomeOverride = Path.Combine(_root, "config") });

        Assert.Equal(0, await repl.RunOneShotAsync("go"));

        var parentResults = ToolResults(parent.Bodies[^1]);
        Assert.All(new[] { "p1", "p2", "p3" }, id => Assert.Contains(Marker, parentResults[id]));
        Assert.Equal("child done", parentResults["spawn"]);
        var childResults = ToolResults(child.Bodies[^1]);
        Assert.Contains(Marker, childResults["k2"]);
        Assert.DoesNotContain(Marker, childResults["k3"]);

        string id = SessionFiles.IdOf(SessionFiles.Single(Sessions));
        Assert.Empty(LoopLines(LogPath(id)));
        var loop = Assert.Single(LoopLines(LogPath(id + ".1")));
        Assert.Equal("Read", loop.GetProperty("tool").GetString());
        Assert.Equal(3, loop.GetProperty("count").GetInt32());
        Assert.Equal(2, loop.GetProperty("limit").GetInt32());
        Assert.Equal("q", loop.GetProperty("profile").GetString());
    }
}
