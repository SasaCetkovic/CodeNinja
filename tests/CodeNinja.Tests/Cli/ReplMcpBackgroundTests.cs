using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Mcp;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The MCP servers of the interactive new-session start (<see cref="ReplOptions.BackgroundLoad"/>), over the stdio
/// fixture: the prompt is drawn while they still connect, the first turn waits for the load (saying so) and sends their
/// tools, <c>/context</c> counts them under their server, the connector's warnings reach stderr once, also when the
/// session ends at the prompt they came during, and disposing the REPL while they connect releases them promptly.
/// </summary>
public sealed class ReplMcpBackgroundTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-mcp-bg-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly Errors _stderr = new();

    private sealed class Errors : StringWriter
    {
        public TaskCompletionSource Connecting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value == "connecting MCP servers…") Connecting.TrySetResult();
        }
    }

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplMcpBackgroundTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static Settings Settings(Dictionary<string, McpServerSettings> servers) => new(
        DefaultProfile: "first",
        Profiles: [new("first", Model: "first", Endpoint: "https://example.invalid/v1", ApiKey: "key", PromptVariant: "glm")],
        Jev: new JevSettings(ApiKey: ""),
        Mcp: new McpSettings(servers, ConnectTimeout: 30));

    private sealed class Handler : HttpMessageHandler
    {
        private readonly List<string> _bodies = [];

        public string[] Bodies
        {
            get { lock (_bodies) return [.. _bodies]; }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (_bodies) _bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"done\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>Typed input: each string is a line; each action runs when the REPL asks for the next line.</summary>
    private sealed class ScriptedInput(params object[] items) : TextReader
    {
        private readonly Queue<object> _items = new(items);

        public override string? ReadLine()
        {
            while (_items.TryDequeue(out var item))
            {
                if (item is Action action) action();
                else return (string)item;
            }

            return null;
        }
    }

    private Task<Repl> CreateAsync(Settings settings, Handler handler, TextReader input, SessionLogContext? log = null) =>
        TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("first"), new ConsoleTerminal(input, _stdout, _stderr, width: 200),
            new ReplOptions
            {
                LogContext = log,
                ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "first",
                RepoMapFactory = (_, _, _) => Task.FromResult(RepoMapSnapshot.Empty), UserHomeOverride = Path.Combine(_root, "home"),
                XdgConfigHomeOverride = Path.Combine(_root, "config"), BackgroundLoad = true
            });

    private static string ToolNames(string body)
    {
        using var json = JsonDocument.Parse(body);
        return string.Join(",", json.RootElement.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()));
    }

    [Fact]
    public async Task ThePrompt_IsDrawnBeforeTheServersHaveConnected_AndTheFirstTurnWaitsForTheLoad_AndSendsTheirTools()
    {
        using var stdio = new StdioMcpFixture(holdList: true);
        var handler = new Handler();
        var clock = Stopwatch.StartNew();
        TimeSpan? firstPrompt = null;
        var input = new ScriptedInput(new Action(() => firstPrompt = clock.Elapsed), "hello");

        await using (var repl = await CreateAsync(Settings(new() { ["slow"] = stdio.Settings }), handler, input))
        {
            var run = repl.RunAsync();
            try
            {
                await _stderr.Connecting.Task.WaitAsync(TimeSpan.FromSeconds(4));
                await stdio.WaitForRequestAsync("tools/list");
                Assert.Empty(handler.Bodies);
                Assert.False(run.IsCompleted);
            }
            finally
            {
                stdio.ReleaseReply();
                Assert.Equal(0, await run);
            }
        }

        Assert.True(firstPrompt < TimeSpan.FromSeconds(4), $"the first prompt came after {firstPrompt}");
        Assert.Contains("mcp__slow__echo", ToolNames(Assert.Single(handler.Bodies)));
        Assert.Contains("connecting MCP servers…", _stderr.ToString());
        Assert.DoesNotContain("loading repository map…", _stderr.ToString());
        Assert.Contains("done", _stdout.ToString());
    }

    [Fact]
    public async Task TheConnectorsWarnings_ReachStderrOnce_AndTheHealthyServersToolsTheFirstRequest()
    {
        using var healthy = new StdioMcpFixture();
        var handler = new Handler();
        var settings = Settings(new() { ["healthy"] = healthy.Settings, ["broken"] = new(Command: "missing-executable-secret") });

        await using (var repl = await CreateAsync(settings, handler, new ScriptedInput("hello", "again")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        string stderr = _stderr.ToString();
        Assert.Single(stderr.Split('\n'), line => line.Contains("MCP server 'broken'", StringComparison.Ordinal));
        Assert.DoesNotContain("missing-executable-secret", stderr);
        Assert.Equal(2, handler.Bodies.Length);
        Assert.All(handler.Bodies, body => Assert.Contains("mcp__healthy__echo", ToolNames(body)));
        Assert.DoesNotContain("mcp__broken", ToolNames(handler.Bodies[0]));
    }

    [Fact]
    public async Task Context_AfterTheLoadAdoptedTheServers_HasTheirRow_AndTheBuiltInRowLeavesThemOut()
    {
        using var stdio = new StdioMcpFixture();
        var handler = new Handler();

        await using (var repl = await CreateAsync(Settings(new() { ["fixture-srv"] = stdio.Settings }), handler, new ScriptedInput("hello", "/context")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        long Row(string label) => long.Parse(Regex.Match(_stdout.ToString(), Regex.Escape(label) + @"\s.*?~([\d,]+)").Groups[1].Value.Replace(",", ""));
        var functions = JsonDocument.Parse(Assert.Single(handler.Bodies)).RootElement.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("function")).ToArray();
        long Estimate(bool mcp) => functions.Where(f => f.GetProperty("name").GetString()!.StartsWith("mcp__", StringComparison.Ordinal) == mcp)
            .Sum(f => TokenEstimator.Estimate(f.GetRawText()));
        Assert.True(Estimate(mcp: true) > 0);
        Assert.Equal(Estimate(mcp: true), Row("MCP server 'fixture-srv'"));
        Assert.Equal(Estimate(mcp: false), Row("built-in tools"));
    }

    [Fact]
    public async Task AWarningThatCameWhileThePromptWaited_IsPrinted_WhenTheSessionEndsThere()
    {
        using var failing = new StdioMcpFixture(holdList: true, failList: true);
        using var log = SessionLogContext.Bound(Sessions, "startup");
        var input = new ScriptedInput(new Action(() =>
        {
            // Fail discovery only once the prompt is waiting. The connector logs the failure after it queues the warning.
            failing.ReleaseReply();
            Assert.True(SpinWait.SpinUntil(() => File.Exists(log.FilePath) &&
                LockedFile.Read(log.FilePath).Contains("connection or tool discovery failed"), TimeSpan.FromSeconds(3)));
            Assert.DoesNotContain("MCP server 'failing'", _stderr.ToString());
        }), "/exit");

        await using (var repl = await CreateAsync(Settings(new() { ["failing"] = failing.Settings }), new Handler(), input, log))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Single(_stderr.ToString().Split('\n'), line => line.Contains("MCP server 'failing'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisposingTheReplWhileTheServersConnect_ReleasesThemPromptly_AndWritesNoSession()
    {
        using var stdio = new StdioMcpFixture(holdList: true);
        var clock = new Stopwatch();
        await using (var repl = await CreateAsync(Settings(new() { ["stuck"] = stdio.Settings }), new Handler(), new ScriptedInput("/exit")))
        {
            await stdio.WaitForRequestAsync("tools/list");
            clock.Start();
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
        await McpConnectionsTests.WaitForAsync(() => !stdio.Running);
        Assert.Empty(SessionFiles.All(Sessions));
        Assert.DoesNotContain("MCP server", _stderr.ToString());
    }
}
