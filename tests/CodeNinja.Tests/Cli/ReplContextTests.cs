using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR26 through the REPL: <c>/context</c>, the context meter after each interactive prompt and the
/// <c>context.warnPercent</c> warning, with provider-reported and estimated fills, children, <c>/profile</c> and
/// <c>/resume</c>; all of it display-only (NFR18).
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

    private sealed class FailingHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"error\":{\"message\":\"bad request\"}}", Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>Runs <paramref name="onRequest"/> (which cancels the turn) and then honours the request's cancellation.</summary>
    private sealed class CancellingHandler(Action onRequest) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            onRequest();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("the turn was not cancelled");
        }
    }

    private sealed class Hooks(Func<string, HookProcessOutput> run) : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default) => Task.FromResult(run(command));
    }

    private static HookProcessOutput HookOk() => new(0, "{}", "", false, TimeSpan.FromMilliseconds(1));
    private static HookProcessOutput HookBlock(string reason) => new(2, "", reason, false, TimeSpan.FromMilliseconds(1));

    private static string Content(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });

    private static string Usage(long promptTokens) =>
        JsonSerializer.Serialize(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = promptTokens, completion_tokens = 3, total_tokens = promptTokens + 3 } });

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
                            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });

    private static Settings CreateSettings(int? window = 128_000, int? warnPercent = null, HookSettings? hooks = null) => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm",
                ContextWindow: window),
            ["q"] = new Profile(ModelId: "m2", Provider: new ProviderSettings("https://q.example.com", "k"), PromptVariant: "glm",
                ContextWindow: 256_000)
        },
        Tools: new ToolSettings(MaxIterations: 10),
        Hooks: hooks,
        // Hermetic: an empty key keeps Jev offline even when TYPESAFE_API_KEY is set.
        Jev: new JevSettings(ApiKey: ""),
        Context: warnPercent is int percent ? new ContextSettings(percent) : null);

    private Repl CreateRepl(Func<Profile, IChatClient> clients, TextReader input, Settings settings,
        AgentMode mode = AgentMode.Ask, IHookProcessExecutor? hooks = null) =>
        new(Project, settings, settings.Profiles!["p"], new ConsoleTerminal(input, _stdout, _stderr, width: 200), clients,
            sessionFolder: Sessions, profileName: "p", initialMode: mode, hookExecutor: hooks,
            userHomeOverride: Home, xdgConfigHomeOverride: Config);

    private Repl CreateRepl(HttpMessageHandler handler, string input, Settings? settings = null, AgentMode mode = AgentMode.Ask,
        IHookProcessExecutor? hooks = null) =>
        CreateRepl(p => new ChatCompletionsClient(new HttpClient(handler), p), new StringReader(input),
            settings ?? CreateSettings(), mode, hooks);

    // Lines without the "> " prompts in front of them; a command that prints nothing leaves two prompts on one line.
    private static string[] Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Select(WithoutPrompts).ToArray();

    private static string WithoutPrompts(string line)
    {
        while (line.StartsWith("> ", StringComparison.Ordinal))
        {
            line = line[2..];
        }
        return line;
    }

    private string[] StdoutLines => Lines(_stdout.ToString());

    private string[] StderrLines => Lines(_stderr.ToString()).Where(line => line.Length > 0).ToArray();

    // The meter and warning lines on stderr, in order.
    private string[] ContextLines => StderrLines
        .Where(line => line.StartsWith("context ", StringComparison.Ordinal) ||
                       line.StartsWith("warning: the context", StringComparison.Ordinal))
        .ToArray();

    private string[] MeterLines => StderrLines.Where(line => line.StartsWith("context ", StringComparison.Ordinal)).ToArray();

    /// <summary>The rows of the last <c>/context</c> listing on stdout, from the header to the footer.</summary>
    private string[] LastListing()
    {
        var lines = StdoutLines;
        int start = Array.FindLastIndex(lines, line =>
            line.StartsWith("Context window of profile ", StringComparison.Ordinal) ||
            line.StartsWith("Profile '", StringComparison.Ordinal));
        Assert.True(start >= 0, _stdout.ToString());
        int end = Array.FindIndex(lines, start, line => line == ContextUsage.Footer);
        Assert.True(end > start, _stdout.ToString());
        return lines[start..(end + 1)];
    }

    private static readonly Regex RowPattern = new(@"^(?<label>.+?)\s+(?<count>~?[\d,]+)(?:\s+(?<share>\d+\.\d%))?(?:\s+(?<note>\(.+\)))?$");

    private static (string Label, string Count, string Share, string Note) Row(string line)
    {
        var match = RowPattern.Match(line);
        Assert.True(match.Success, line);
        return (match.Groups["label"].Value, match.Groups["count"].Value, match.Groups["share"].Value, match.Groups["note"].Value);
    }

    private static long Tokens(string count) => long.Parse(count.TrimStart('~').Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task ProviderFill_ShowsTheReportedTokensAgainstTheWindow()
    {
        using var repl = CreateRepl(new Handler(Answer("hello", 54_321)), "hi\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(["context 42% · 54k / 128k"], ContextLines);
    }

    [Fact]
    public async Task NoUsageReported_TheMeterIsTheSumOfTheEstimatedParts()
    {
        using var repl = CreateRepl(new Handler(Answer("hello")), "hi\n/context\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        var listing = LastListing();
        var rows = listing[1..^1].Select(Row).ToArray();
        var total = rows[^1];
        Assert.Equal("total", total.Label);
        Assert.StartsWith("~", total.Count);
        Assert.Equal(ContextUsage.EstimateNote, total.Note);
        long sum = rows[..^1].Sum(r => Tokens(r.Count));
        Assert.Equal(sum, Tokens(total.Count));
        Assert.True(sum > 0);

        string meter = Assert.Single(MeterLines);
        Assert.Equal($"context ~{sum * 100 / 128_000}% · ~{ContextMeter.FormatCompact(sum)} / 128k (estimate)", meter);
    }

    [Fact]
    public async Task NoWindow_HasNoPercentages_AndNeverWarns()
    {
        var settings = CreateSettings(window: null, warnPercent: 1);
        using var repl = CreateRepl(new Handler(Answer("hello", 54_321)), "hi\n/context\n/exit\n", settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(["context 54k"], ContextLines);
        var listing = LastListing();
        Assert.Equal("Profile 'p' has no contextWindow, so shares are not shown.", listing[0]);
        Assert.Equal("total", Row(listing[^2]).Label);
        Assert.Equal("54,321", Row(listing[^2]).Count);
        Assert.Equal(ContextUsage.ProviderNote, Row(listing[^2]).Note);
        Assert.DoesNotContain("%", _stdout.ToString());
        Assert.DoesNotContain("%", _stderr.ToString());
    }

    [Fact]
    public async Task BeforeAnyTurn_ContextListsEveryPart_AndAnEstimatedTotal()
    {
        var handler = new Handler();
        using var repl = CreateRepl(handler, "/context\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        var listing = LastListing();
        Assert.Equal("Context window of profile 'p': 128,000 tokens", listing[0]);
        var rows = listing[1..^1].Select(Row).ToArray();
        Assert.Equal(["system prompt", "project instructions", "skill catalog", "repo map", "built-in tools", "history", "total"],
            rows.Select(r => r.Label));
        Assert.All(rows[..^1], r =>
        {
            Assert.StartsWith("~", r.Count);
            Assert.EndsWith("%", r.Share);
        });
        Assert.Equal("~0", rows[^2].Count);
        Assert.Equal(rows[..^1].Sum(r => Tokens(r.Count)), Tokens(rows[^1].Count));
        Assert.StartsWith("~", rows[^1].Count);
        Assert.Equal(ContextUsage.EstimateNote, rows[^1].Note);
        Assert.True(Tokens(rows[0].Count) > 0 && Tokens(rows[4].Count) > 0);

        // A slash command prints no meter and sends nothing.
        Assert.Empty(StderrLines);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task Warning_PrintsOncePerCrossingOfWarnPercent()
    {
        var settings = CreateSettings(window: 100_000, warnPercent: 60);
        var handler = new Handler(Answer("a", 50_000), Answer("b", 62_000), Answer("c", 70_000), Answer("d", 55_000), Answer("e", 61_000));
        using var repl = CreateRepl(handler, "one\ntwo\nthree\nfour\nfive\n/exit\n", settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 50% · 50k / 100k",
            "context 62% · 62k / 100k",
            "warning: the context is 62% full (context.warnPercent is 60)",
            "context 70% · 70k / 100k",
            "context 55% · 55k / 100k",
            "context 61% · 61k / 100k",
            "warning: the context is 61% full (context.warnPercent is 60)"
        ], ContextLines);
    }

    [Fact]
    public async Task Over100Percent_ShowsThePercent_AndWarns()
    {
        using var repl = CreateRepl(new Handler(Answer("big", 140_000)), "hi\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 109% · 140k / 128k",
            "warning: the context is 109% full (context.warnPercent is 60)"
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

        using var repl = CreateRepl(Clients, new StringReader("delegate\n/context\n/exit\n"), CreateSettings(window: 10_000));
        Assert.Equal(0, await repl.RunAsync());

        Assert.Single(child.Bodies);
        Assert.Equal(2, parent.Bodies.Count);
        Assert.Equal(["context 10% · 1k / 10k"], ContextLines);
        var total = Row(LastListing()[^2]);
        Assert.Equal("1,000", total.Count);
        Assert.Equal(ContextUsage.ProviderNote, total.Note);
    }

    [Fact]
    public async Task ProfileSwitch_KeepsTheReportedTokens_AndUsesTheNewWindow()
    {
        using var repl = CreateRepl(new Handler(Answer("hello", 54_321)), "hi\n/profile q\n/context\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        var listing = LastListing();
        Assert.Equal("Context window of profile 'q': 256,000 tokens", listing[0]);
        var total = Row(listing[^2]);
        Assert.Equal(("total", "54,321", "21.2%", ContextUsage.ProviderNote), total);
    }

    [Fact]
    public async Task ProfileSwitch_RequestsAfterItUpdateTheFill()
    {
        using var repl = CreateRepl(new Handler(Answer("one", 54_321), Answer("two", 200_000)), "hi\n/profile q\nagain\n/context\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 42% \u00b7 54k / 128k",
            "context 78% \u00b7 200k / 256k",
            "warning: the context is 78% full (context.warnPercent is 60)"
        ], ContextLines);
        Assert.Equal("200,000", Row(LastListing()[^2]).Count);
    }

    [Fact]
    public async Task Resume_ResetsTheReportedTokens_AndRearmsTheWarning()
    {
        var settings = CreateSettings(window: 100_000);
        string earlier;
        using (var first = CreateRepl(new Handler(Answer("first", 1_000)), "hi\n/exit\n", settings))
        {
            Assert.Equal(0, await first.RunAsync());
            earlier = first.Session.SessionId;
        }
        _stdout.GetStringBuilder().Clear();
        _stderr.GetStringBuilder().Clear();

        var handler = new Handler(Answer("one", 70_000), Answer("two", 70_000));
        using var repl = CreateRepl(handler, $"hi\n/resume {earlier}\n/context\nagain\n/exit\n", settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(earlier, repl.Session.SessionId);
        // After the resume nothing is reported yet: the total is an estimate.
        var total = Row(LastListing()[^2]);
        Assert.StartsWith("~", total.Count);
        Assert.Equal(ContextUsage.EstimateNote, total.Note);
        // The latch re-armed although the fill never dropped below context.warnPercent.
        Assert.Equal(
        [
            "context 70% · 70k / 100k",
            "warning: the context is 70% full (context.warnPercent is 60)",
            "context 70% · 70k / 100k",
            "warning: the context is 70% full (context.warnPercent is 60)"
        ], ContextLines);
    }

    [Fact]
    public async Task FailedResume_KeepsTheReportedTokens()
    {
        using var repl = CreateRepl(new Handler(Answer("hello", 54_321)), $"hi\n/resume {Guid.NewGuid()}\n/context\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains(StderrLines, line => line.StartsWith("session not found: ", StringComparison.Ordinal));
        Assert.Equal("54,321", Row(LastListing()[^2]).Count);
    }

    [Theory]
    [InlineData("/context x")]
    [InlineData("/context --all")]
    [InlineData("/CONTEXT now")]
    public async Task AnyArgument_PrintsUsageAndNothingElse(string command)
    {
        using var repl = CreateRepl(new Handler(), command + "\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(["Usage: /context", ""], StdoutLines[1..]);
        Assert.Empty(StderrLines);
    }

    [Fact]
    public async Task HelpListsContext()
    {
        using var repl = CreateRepl(new Handler(), "/help\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains(StdoutLines, line => line.StartsWith("  /context ", StringComparison.Ordinal));
        Assert.Empty(StderrLines);
    }

    [Fact]
    public async Task FailedTurn_PrintsNoMeter()
    {
        var handler = new FailingHandler();
        using var repl = CreateRepl(handler, "hi\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.True(handler.Requests > 0);
        Assert.Contains(StderrLines, line => line.StartsWith("Error: ", StringComparison.Ordinal));
        Assert.Empty(MeterLines);
    }

    [Fact]
    public async Task CancelledTurn_PrintsNoMeter()
    {
        var settings = CreateSettings();
        ConsoleTerminal? terminal = null;
        var handler = new CancellingHandler(() => terminal!.HandleCancelKey());
        terminal = new ConsoleTerminal(new StringReader("hi\n/exit\n"), _stdout, _stderr, width: 200);
        using var repl = new Repl(Project, settings, settings.Profiles!["p"], terminal,
            p => new ChatCompletionsClient(new HttpClient(handler), p), sessionFolder: Sessions, profileName: "p",
            userHomeOverride: Home, xdgConfigHomeOverride: Config);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(1, handler.Requests);
        Assert.Contains("Turn cancelled.", StderrLines);
        Assert.Empty(MeterLines);
    }

    [Fact]
    public async Task BlockedPrompt_PrintsNoMeter()
    {
        var hooks = new HookSettings(UserPromptSubmit: [new(Matcher: "*", Hooks: [new(Command: "gate")])]);
        var handler = new Handler(Answer("never", 54_321));
        using var repl = CreateRepl(handler, "hi\n/exit\n", CreateSettings(hooks: hooks), hooks: new Hooks(_ => HookBlock("Rule violated")));
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(["Rule violated"], StderrLines);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task Meter_PrintsOnceAfterStopHookContinuations()
    {
        int stops = 0;
        var hooks = new HookSettings(Stop: [new(Matcher: "*", Hooks: [new(Command: "stop")])]);
        var handler = new Handler(Answer("first", 1_000), Answer("continued", 2_000));
        using var repl = CreateRepl(handler, "hi\n/exit\n", CreateSettings(window: null, hooks: hooks),
            hooks: new Hooks(_ => ++stops == 1 ? HookBlock("keep going") : HookOk()));
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal(["context 2k"], ContextLines);
    }

    [Fact]
    public async Task Meter_PrintsOnceAfterThePlanHandoffEnds()
    {
        string plan = Path.Combine(Project, ".agents", "plans", "x.md");
        var handler = new Handler(
            [ToolCall("w", "Write", new { file_path = plan, content = "# Plan\n" }), Usage(1_000)],
            Answer("planned", 2_000),
            Answer("implemented", 3_000));
        using var repl = CreateRepl(handler, "plan it\ny\n/exit\n", CreateSettings(window: null), AgentMode.Plan);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(3, handler.Bodies.Count);
        Assert.Contains(Repl.PlanOffer, _stdout.ToString());
        Assert.Equal(["context 3k"], ContextLines);
    }

    [Fact]
    public async Task OneShotRun_PrintsNoMeterOrWarning()
    {
        var settings = CreateSettings();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var handler = new Handler(Answer("answer", 140_000));
        using var repl = new Repl(Project, settings, settings.Profiles!["p"], new OneShotTerminal(stdout, stderr),
            p => new ChatCompletionsClient(new HttpClient(handler), p), sessionFolder: Sessions, profileName: "p",
            userHomeOverride: Home, xdgConfigHomeOverride: Config);

        Assert.Equal(0, await repl.RunOneShotAsync("hi"));
        Assert.Single(handler.Bodies);
        Assert.DoesNotContain("context ", stderr.ToString());
        Assert.DoesNotContain("warning: the context", stderr.ToString());
        Assert.DoesNotContain("context ", stdout.ToString());
    }

    [Fact]
    public async Task DisplayOnly_NothingReachesTheSessionFileTheTranscriptARequestOrTheLog()
    {
        var settings = CreateSettings(warnPercent: 40);
        var handler = new Handler(Answer("one", 54_321), Answer("two", 60_000), Answer("three", 61_000));
        using var repl = CreateRepl(handler, "hi\n/context\nagain\n/context\nthird\n/exit\n", settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("context 42% · 54k / 128k", StderrLines);
        Assert.Contains("warning: the context is 42% full (context.warnPercent is 40)", StderrLines);
        Assert.Contains(StdoutLines, line => line.StartsWith("Context window of profile ", StringComparison.Ordinal));

        // Every meter and warning line actually printed, every /context header and total note, and the footer; each
        // also in its JSON-escaped form (the meter's U+00B7 is escaped in JSON).
        Assert.Equal(4, ContextLines.Length);
        string[] markers =
        [
            .. ContextLines,
            .. StdoutLines.Where(line => line.StartsWith("Context window of profile ", StringComparison.Ordinal)),
            .. StdoutLines.Where(line => line.StartsWith("total ", StringComparison.Ordinal)).Select(line => Row(line).Note),
            ContextUsage.Footer
        ];
        Assert.Equal(4 + 2 + 2 + 1, markers.Length);
        string sessionFile = LockedFile.Read(repl.SessionFilePath);
        string log = LockedFile.Read(Path.Combine(Sessions, repl.Session.SessionId + ".log.jsonl"));
        string transcript = string.Join("\n", repl.Session.Transcript.Select(m => m.Text));
        foreach (string marker in markers.SelectMany(m => new[] { m, JsonSerializer.Serialize(m)[1..^1] }))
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
