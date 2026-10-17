using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tests.Mcp;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR26 through the REPL: the context meter after each interactive prompt and the <c>context.warnPercent</c> warning,
/// with children and <c>/profile</c>; none of it in a one-shot run; the rows of <c>/context</c>; and all of it
/// display-only (NFR18).
/// </summary>
public sealed class ReplContextTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-context-repl-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Home => Path.Combine(_root, "home");
    private string Config => Path.Combine(_root, "config");

    public ReplContextTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Config);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Serves request <c>i</c> the SSE chunks <c>responses[i]</c>; a request past the script gets a plain answer.</summary>
    private sealed class Handler(params string[][] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            int index;
            lock (Bodies)
            {
                Bodies.Add(body);
                index = Bodies.Count - 1;
            }
            var chunks = index < responses.Length ? responses[index] : [Content("extra")];
            string sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>Reads <paramref name="lines"/> in order, recording how long stdout was when each line was read.</summary>
    private sealed class MarkingReader(StringWriter stdout, params string[] lines) : TextReader
    {
        private int _next;

        public List<int> Marks { get; } = [];

        public override string? ReadLine()
        {
            Marks.Add(stdout.GetStringBuilder().Length);
            return _next < lines.Length ? lines[_next++] : null;
        }
    }

    private static string Content(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }, TestJson.Options);

    private static string Usage(long promptTokens) =>
        JsonSerializer.Serialize(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = promptTokens, completion_tokens = 3, total_tokens = promptTokens + 3 } }, TestJson.Options);

    private static string[] Answer(string text, long? promptTokens = null) =>
        promptTokens is long tokens ? [Content(text), Usage(tokens)] : [Content(text)];

    private static string ToolCall(string id, string name, object arguments) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments, TestJson.Options) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        }, TestJson.Options);

    /// <summary>
    /// Profile <c>p</c> (the default, with <paramref name="window"/>), plus each of <paramref name="extraProfiles"/>
    /// with its own window and its name as the model id.
    /// </summary>
    private static Settings CreateSettings(int? window = 128_000, int? warnPercent = null,
        params (string Name, int? Window)[] extraProfiles)
    {
        var profiles = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm",
                ContextWindow: window)
        };
        foreach (var (name, extraWindow) in extraProfiles)
        {
            profiles[name] = new Profile(ModelId: name, Provider: new ProviderSettings("https://p.example.com", "k"),
                PromptVariant: "glm", ContextWindow: extraWindow);
        }

        return new Settings(
            DefaultProfile: "p",
            Profiles: profiles,
            Tools: new ToolSettings(MaxIterations: 10),
            // Hermetic: an empty key keeps Jev offline even when TYPESAFE_API_KEY is set.
            Jev: new JevSettings(ApiKey: ""),
            Context: warnPercent is int percent ? new ContextSettings(percent) : null);
    }

    private Task<Repl> CreateReplAsync(Func<Profile, IChatClient> clients, TextReader input, Settings settings) =>
        TestRepl.CreateAsync(Project, settings, settings.Profiles!["p"], new ConsoleTerminal(input, _stdout, _stderr, width: 200),
            new ReplOptions { ClientFactory = clients,
            SessionFolder = Sessions, ProfileName = "p", InitialMode = AgentMode.Ask,
            UserHomeOverride = Home, XdgConfigHomeOverride = Config });

    private Task<Repl> CreateReplAsync(HttpMessageHandler handler, TextReader input, Settings? settings = null) =>
        CreateReplAsync(p => new ChatCompletionsClient(new HttpClient(handler), p), input, settings ?? CreateSettings());

    // Lines without the prompts in front of them; a command that prints nothing leaves two prompts on one line.
    private static string[] Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Select(Prompts.StripAll).ToArray();

    /// <summary>
    /// The meter and warning lines on stderr, in order, each warning (the line that points at <c>/handoff</c>) as
    /// <c>warning</c>.
    /// </summary>
    private string[] ContextLines => Lines(_stderr.ToString())
        .Where(line => line.StartsWith("context ", StringComparison.Ordinal) || line.Contains("/handoff", StringComparison.Ordinal))
        .Select(line => line.StartsWith("context ", StringComparison.Ordinal) ? line : "warning")
        .ToArray();

    [Fact]
    public async Task Warning_PrintsOncePerCrossingOfWarnPercent()
    {
        var settings = CreateSettings(window: 100_000, warnPercent: 60);
        var handler = new Handler(Answer("a", 50_000), Answer("b", 62_000), Answer("c", 70_000), Answer("d", 55_000), Answer("e", 61_000));
        await using var repl = await CreateReplAsync(handler, new StringReader("one\ntwo\nthree\nfour\nfive\n/exit\n"), settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 50% · 50k / 100k",
            "context 62% · 62k / 100k",
            "warning",
            "context 70% · 70k / 100k",
            "context 55% · 55k / 100k",
            "context 61% · 61k / 100k",
            "warning"
        ], ContextLines);
    }

    [Fact]
    public async Task ChildUsage_NeverUpdatesTheFill()
    {
        var parent = new Handler(
            [ToolCall("s1", "Agent", new { description = "inspect", prompt = "independent task" }), Usage(1000)],
            Answer("done"));
        var child = new Handler(Answer("child answer", 900_000));
        var handlers = new Queue<Handler>([parent, child]);
        IChatClient Clients(Profile profile)
        {
            lock (handlers) return new ChatCompletionsClient(new HttpClient(handlers.Dequeue()), profile);
        }

        await using var repl = await CreateReplAsync(Clients, new StringReader("delegate\n/exit\n"), CreateSettings(window: 10_000));
        Assert.Equal(0, await repl.RunAsync());

        Assert.Single(child.Bodies);
        Assert.Equal(2, parent.Bodies.Count);
        Assert.Equal(["context 10% · 1k / 10k"], ContextLines);
    }

    /// <summary>
    /// DW-170: 70% warns on p's 100k window. A <c>/profile</c> that drops the fill below <c>warnPercent</c> (200k: 35%)
    /// rearms the warning; one that keeps it above (110k: 63%) does not, and neither does a failed switch ('nope' is no
    /// profile; 'broken' has a 200k window but no client), after which the next request still goes to p's model.
    /// </summary>
    [Theory]
    [InlineData("wide", 150_000, "wide", "context 75% · 150k / 200k", true)]
    [InlineData("near", 80_000, "near", "context 72% · 80k / 110k", false)]
    [InlineData("nope", 70_000, "m", "context 70% · 70k / 100k", false)]
    [InlineData("broken", 70_000, "m", "context 70% · 70k / 100k", false)]
    public async Task ProfileSwitch_RearmsTheWarning_OnlyWhenItDropsTheFillBelowWarnPercent(string target, long secondTokens,
        string secondModel, string secondMeter, bool warnsAgain)
    {
        var handler = new Handler(Answer("one", 70_000), Answer("two", secondTokens));
        IChatClient Clients(Profile profile) => profile.ModelId == "broken"
            ? throw new InvalidOperationException("no client for this profile")
            : new ChatCompletionsClient(new HttpClient(handler), profile);
        var settings = CreateSettings(100_000, 60, ("wide", 200_000), ("near", 110_000), ("broken", 200_000));
        await using var repl = await CreateReplAsync(Clients, new StringReader($"one\n/profile {target}\ntwo\n/exit\n"), settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(["context 70% · 70k / 100k", "warning", secondMeter, .. warnsAgain ? new[] { "warning" } : []], ContextLines);
        Assert.Equal(2, handler.Bodies.Count);
        using var second = JsonDocument.Parse(handler.Bodies[1]);
        Assert.Equal(secondModel, second.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task OneShotRun_PrintsNoMeterOrWarning()
    {
        var settings = CreateSettings();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var handler = new Handler(Answer("answer", 140_000));
        await using var repl = await TestRepl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(stdout, stderr),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "p",
            UserHomeOverride = Home, XdgConfigHomeOverride = Config });

        Assert.Equal(0, await repl.RunOneShotAsync("hi"));
        Assert.Single(handler.Bodies);
        Assert.DoesNotContain("context ", stderr.ToString());
        Assert.DoesNotContain("context ", stdout.ToString());
    }

    [Fact]
    public async Task ContextListing_HasARowPerPartWithAnMcpServerRow_AndTotalsTheProviderReportedTokens()
    {
        using var stdio = new StdioMcpFixture();
        var settings = CreateSettings() with { Mcp = new(new() { ["fixture-srv"] = stdio.Settings }, ConnectTimeout: 10) };
        var handler = new Handler(Answer("one", 54_321));
        var input = new MarkingReader(_stdout, "hi", "/context", "/exit");
        await using var repl = await CreateReplAsync(handler, input, settings);
        Assert.Equal(0, await repl.RunAsync());

        string[] listing = [.. Lines(_stdout.ToString()[input.Marks[1]..input.Marks[2]]).Where(line => line.Trim().Length > 0)];
        // The estimated rows, in order: system prompt, instructions, catalog, repo map, built-in tools, one per MCP server
        // and the history.
        var rows = listing.Select(line => (Line: line, Match: Regex.Match(line, @"\s~([\d,]+)(\s|$)")))
            .Where(row => row.Match.Success)
            .Select(row => (row.Line, Tokens: long.Parse(row.Match.Groups[1].Value.Replace(",", ""))))
            .ToArray();
        Assert.Equal(7, rows.Length);
        Assert.Contains("'fixture-srv'", rows[5].Line);
        Assert.All(new[] { 0, 4, 5, 6 }, i => Assert.True(rows[i].Tokens > 0, rows[i].Line));
        // The tool rows estimate the function objects the request sent: built-in tools, then the MCP server's.
        var functions = JsonDocument.Parse(handler.Bodies[0]).RootElement.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("function")).ToArray();
        long Estimate(bool mcp) => functions.Where(f => f.GetProperty("name").GetString()!.StartsWith("mcp__") == mcp)
            .Sum(f => TokenEstimator.Estimate(f.GetRawText()));
        Assert.Equal(Estimate(mcp: false), rows[4].Tokens);
        Assert.Equal(Estimate(mcp: true), rows[5].Tokens);
        // The total row is the provider-reported prompt tokens, not an estimate.
        string total = Assert.Single(listing, line => line.Contains("54,321", StringComparison.Ordinal));
        Assert.DoesNotContain("~", total);
        Assert.True(Array.IndexOf(listing, total) > Array.IndexOf(listing, rows[^1].Line));
    }

    [Fact]
    public async Task DisplayOnly_NothingReachesTheSessionFileTheTranscriptARequestOrTheLog()
    {
        var settings = CreateSettings(warnPercent: 40);
        var handler = new Handler(Answer("one", 54_321), Answer("two", 60_000), Answer("three", 61_000));
        var input = new MarkingReader(_stdout, "hi", "/context", "again", "/context", "third", "/exit");
        await using var repl = await CreateReplAsync(handler, input, settings);
        Assert.Equal(0, await repl.RunAsync());

        // Every meter and warning line actually printed, and every line of both /context listings; each also in its
        // JSON-escaped form (the meter's U+00B7 is escaped in JSON).
        string[] printed = Lines(_stderr.ToString())
            .Where(line => line.StartsWith("context ", StringComparison.Ordinal) || line.Contains("/handoff", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(["context 42% · 54k / 128k", "warning"], ContextLines[..2]);
        Assert.Equal(4, printed.Length);
        string[] listings = [.. new[] { 1, 3 }.SelectMany(i => Lines(_stdout.ToString()[input.Marks[i]..input.Marks[i + 1]]))
            .Where(line => line.Trim().Length > 0)];
        Assert.True(listings.Length >= 4, _stdout.ToString());
        string session = SessionFiles.Single(Sessions);
        string sessionFile = LockedFile.Read(session);
        string log = LockedFile.Read(Path.Combine(Sessions, SessionFiles.IdOf(session) + ".log.jsonl"));
        string transcript = string.Join("\n", SessionFiles.Transcript(session).Select(m => m.Text));
        foreach (string marker in printed.Concat(listings).SelectMany(m => new[] { m, JsonSerializer.Serialize(m, TestJson.Options)[1..^1] }))
        {
            Assert.DoesNotContain(marker, sessionFile);
            Assert.DoesNotContain(marker, log);
            Assert.DoesNotContain(marker, transcript);
            Assert.All(handler.Bodies, body => Assert.DoesNotContain(marker, body));
        }

        Assert.Equal(3, handler.Bodies.Count);
        var requests = handler.Bodies.Select(body => JsonDocument.Parse(body).RootElement).ToArray();
        string SystemMessage(JsonElement request) => request.GetProperty("messages")[0].GetRawText();
        string ToolsOf(JsonElement request) => request.GetProperty("tools").GetRawText();
        Assert.Equal("system", requests[0].GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.All(requests, request =>
        {
            Assert.Equal(SystemMessage(requests[0]), SystemMessage(request));
            Assert.Equal(ToolsOf(requests[0]), ToolsOf(request));
        });
    }
}
