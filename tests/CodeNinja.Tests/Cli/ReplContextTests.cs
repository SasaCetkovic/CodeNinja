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

    /// <summary>
    /// Serves request <c>i</c> the SSE chunks <c>responses[i]</c>; a request past the script gets a plain answer.
    /// <see cref="OnRequest"/>, when set, runs with each request's index before it is answered.
    /// </summary>
    private sealed class Handler(params string[][] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        public Action<int>? OnRequest { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            int index;
            lock (Bodies)
            {
                Bodies.Add(body);
                index = Bodies.Count - 1;
            }
            OnRequest?.Invoke(index);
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

    private static string Reasoning(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { reasoning_content = text } } } });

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

    /// <summary>
    /// Profiles <c>p</c> (the default, with <paramref name="window"/>) and <c>q</c> (256,000), plus each of
    /// <paramref name="extraProfiles"/> with its own window (none when null) and its name as the model id.
    /// </summary>
    private static Settings CreateSettings(int? window = 128_000, int? warnPercent = null, HookSettings? hooks = null,
        (string Name, int? Window)[]? extraProfiles = null)
    {
        var profiles = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm",
                ContextWindow: window),
            ["q"] = new Profile(ModelId: "m2", Provider: new ProviderSettings("https://q.example.com", "k"), PromptVariant: "glm",
                ContextWindow: 256_000)
        };
        foreach (var (name, extraWindow) in extraProfiles ?? [])
        {
            profiles[name] = new Profile(ModelId: name, Provider: new ProviderSettings("https://p.example.com", "k"),
                PromptVariant: "glm", ContextWindow: extraWindow);
        }

        return new Settings(
            DefaultProfile: "p",
            Profiles: profiles,
            Tools: new ToolSettings(MaxIterations: 10),
            Hooks: hooks,
            // Hermetic: an empty key keeps Jev offline even when TYPESAFE_API_KEY is set.
            Jev: new JevSettings(ApiKey: ""),
            Context: warnPercent is int percent ? new ContextSettings(percent) : null);
    }

    /// <summary>The DW-170 setting: <c>p</c> has a 100,000-token window, <c>context.warnPercent</c> is 60, plus <paramref name="profiles"/>.</summary>
    private static Settings SwitchSettings(params (string Name, int? Window)[] profiles) =>
        CreateSettings(window: 100_000, warnPercent: 60, extraProfiles: profiles);

    private Task<Repl> CreateReplAsync(Func<Profile, IChatClient> clients, TextReader input, Settings settings,
        AgentMode mode = AgentMode.Ask, IHookProcessExecutor? hooks = null) =>
        Repl.CreateAsync(Project, settings, settings.Profiles!["p"], new ConsoleTerminal(input, _stdout, _stderr, width: 200),
            new ReplOptions { ClientFactory = clients,
            SessionFolder = Sessions, ProfileName = "p", InitialMode = mode, HookExecutor = hooks,
            UserHomeOverride = Home, XdgConfigHomeOverride = Config });

    private async Task<Repl> CreateReplAsync(HttpMessageHandler handler, string input, Settings? settings = null, AgentMode mode = AgentMode.Ask,
        IHookProcessExecutor? hooks = null) =>
        await CreateReplAsync(p => new ChatCompletionsClient(new HttpClient(handler), p), new StringReader(input),
            settings ?? CreateSettings(), mode, hooks);

    // Lines without the prompts in front of them; a command that prints nothing leaves two prompts on one line.
    private static string[] Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Select(WithoutPrompts).ToArray();

    private static string WithoutPrompts(string line) => Prompts.StripAll(line);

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

    /// <summary>The count column of each <c>history</c> row printed on stdout, in order.</summary>
    private string[] HistoryCounts => StdoutLines
        .Where(line => line.StartsWith(ContextUsage.HistoryLabel + " ", StringComparison.Ordinal))
        .Select(line => Row(line).Count)
        .ToArray();

    /// <summary>The messages of a captured request body other than the system message.</summary>
    private static JsonElement[] NonSystemWireMessages(string requestBody)
    {
        using var request = JsonDocument.Parse(requestBody);
        return request.RootElement.GetProperty("messages").EnumerateArray()
            .Where(message => message.GetProperty("role").GetString() != "system")
            .Select(message => message.Clone())
            .ToArray();
    }

    /// <summary>
    /// DW-173 (Epic 11 retro F4): the history count derived from what the provider received, independently of the
    /// transcript and of <see cref="ContextUsage"/>. It is the shared estimate of every non-system message of the last
    /// request body plus <paramref name="finalAnswer"/>, which joined the history after that request. A message counts
    /// its <c>content</c>, its <c>reasoning_content</c> and each tool call's function name and arguments, the wire
    /// fields <c>ContextUsageTests.HistoryEstimate_MirrorsTheWireMessages</c> pins.
    /// </summary>
    private static long WireHistoryTokens(string lastRequestBody, string finalAnswer)
    {
        long tokens = TokenEstimator.Estimate(finalAnswer);
        foreach (var message in NonSystemWireMessages(lastRequestBody))
        {
            foreach (string field in new[] { "content", "reasoning_content" })
            {
                if (message.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    tokens += TokenEstimator.Estimate(value.GetString());
                }
            }
            if (message.TryGetProperty("tool_calls", out var calls))
            {
                foreach (var call in calls.EnumerateArray())
                {
                    var function = call.GetProperty("function");
                    tokens += TokenEstimator.Estimate(function.GetProperty("name").GetString()) +
                        TokenEstimator.Estimate(function.GetProperty("arguments").GetString());
                }
            }
        }
        return tokens;
    }

    /// <summary>How <c>/context</c> prints an estimated count: <c>~</c> and invariant <c>N0</c>.</summary>
    private static string EstimatedCount(long tokens) => "~" + tokens.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task ProviderFill_ShowsTheReportedTokensAgainstTheWindow()
    {
        await using var repl = await CreateReplAsync(new Handler(Answer("hello", 54_321)), "hi\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(["context 42% · 54k / 128k"], ContextLines);
    }

    [Fact]
    public async Task NoUsageReported_TheMeterIsTheSumOfTheEstimatedParts()
    {
        await using var repl = await CreateReplAsync(new Handler(Answer("hello")), "hi\n/context\n/exit\n");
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
        await using var repl = await CreateReplAsync(new Handler(Answer("hello", 54_321)), "hi\n/context\n/exit\n", settings);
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
        await using var repl = await CreateReplAsync(handler, "/context\n/exit\n");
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
        await using var repl = await CreateReplAsync(handler, "one\ntwo\nthree\nfour\nfive\n/exit\n", settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 50% · 50k / 100k",
            "context 62% · 62k / 100k",
            "warning: the context is 62% full (context.warnPercent is 60); type /handoff to continue in a fresh session",
            "context 70% · 70k / 100k",
            "context 55% · 55k / 100k",
            "context 61% · 61k / 100k",
            "warning: the context is 61% full (context.warnPercent is 60); type /handoff to continue in a fresh session"
        ], ContextLines);
    }

    [Fact]
    public async Task Over100Percent_ShowsThePercent_AndWarns()
    {
        await using var repl = await CreateReplAsync(new Handler(Answer("big", 140_000)), "hi\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 109% · 140k / 128k",
            "warning: the context is 109% full (context.warnPercent is 60); type /handoff to continue in a fresh session"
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

        await using var repl = await CreateReplAsync(Clients, new StringReader("delegate\n/context\n/exit\n"), CreateSettings(window: 10_000));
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
        await using var repl = await CreateReplAsync(new Handler(Answer("hello", 54_321)), "hi\n/profile q\n/context\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        var listing = LastListing();
        Assert.Equal("Context window of profile 'q': 256,000 tokens", listing[0]);
        var total = Row(listing[^2]);
        Assert.Equal(("total", "54,321", "21.2%", ContextUsage.ProviderNote), total);
    }

    [Fact]
    public async Task ProfileSwitch_RequestsAfterItUpdateTheFill()
    {
        await using var repl = await CreateReplAsync(new Handler(Answer("one", 54_321), Answer("two", 200_000)), "hi\n/profile q\nagain\n/context\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 42% \u00b7 54k / 128k",
            "context 78% \u00b7 200k / 256k",
            "warning: the context is 78% full (context.warnPercent is 60); type /handoff to continue in a fresh session"
        ], ContextLines);
        Assert.Equal("200,000", Row(LastListing()[^2]).Count);
    }

    [Fact]
    public async Task ProfileSwitch_ThatDropsTheFillBelowWarnPercent_RearmsTheWarning()
    {
        // DW-170 (Epic 11 retro F1): 70% warns on 100k; /profile to 200k puts the fill at 35%, so the next 75% warns.
        var handler = new Handler(Answer("one", 70_000), Answer("two", 150_000));
        await using var repl = await CreateReplAsync(handler, "one\n/profile wide\n/context\ntwo\n/exit\n", SwitchSettings(("wide", 200_000)));
        Assert.Equal(0, await repl.RunAsync());

        // Every stderr line: the switch and /context print no meter and no warning of their own.
        Assert.Equal(
        [
            "context 70% · 70k / 100k",
            "warning: the context is 70% full (context.warnPercent is 60); type /handoff to continue in a fresh session",
            "context 75% · 150k / 200k",
            "warning: the context is 75% full (context.warnPercent is 60); type /handoff to continue in a fresh session"
        ], StderrLines);
        var listing = LastListing();
        Assert.Equal("Context window of profile 'wide': 200,000 tokens", listing[0]);
        Assert.Equal(("total", "70,000", "35.0%", ContextUsage.ProviderNote), Row(listing[^2]));
    }

    [Fact]
    public async Task ProfileSwitch_ThatKeepsTheFillAtOrAboveWarnPercent_DoesNotRearm()
    {
        // 70% warns on 100k; on 110k the fill is still 63%, so the next 72% does not warn again.
        var handler = new Handler(Answer("one", 70_000), Answer("two", 80_000));
        await using var repl = await CreateReplAsync(handler, "one\n/profile near\ntwo\n/exit\n", SwitchSettings(("near", 110_000)));
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 70% · 70k / 100k",
            "warning: the context is 70% full (context.warnPercent is 60); type /handoff to continue in a fresh session",
            "context 72% · 80k / 110k"
        ], StderrLines);
    }

    [Fact]
    public async Task ProfileSwitch_ThatRaisesTheFill_NeitherWarnsNorDisarms()
    {
        // 50% on 100k leaves the warning armed; /profile to 60k puts the fill at 83% but prints nothing, and the next
        // turn warns.
        var handler = new Handler(Answer("one", 50_000), Answer("two", 50_000));
        await using var repl = await CreateReplAsync(handler, "one\n/profile small\ntwo\n/exit\n", SwitchSettings(("small", 60_000)));
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 50% · 50k / 100k",
            "context 83% · 50k / 60k",
            "warning: the context is 83% full (context.warnPercent is 60); type /handoff to continue in a fresh session"
        ], StderrLines);
    }

    [Fact]
    public async Task ProfileSwitch_ToAProfileWithoutAWindow_LeavesTheLatchUntouched()
    {
        // 70% warns on 100k. Without a window there is no percent, so neither the switch nor the 75k turn re-arms;
        // back on 100k the fill is 75%, so the 80% turn does not warn again.
        var handler = new Handler(Answer("one", 70_000), Answer("two", 75_000), Answer("three", 80_000));
        await using var repl = await CreateReplAsync(handler, "one\n/profile none\ntwo\n/profile p\nthree\n/exit\n", SwitchSettings(("none", null)));
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 70% · 70k / 100k",
            "warning: the context is 70% full (context.warnPercent is 60); type /handoff to continue in a fresh session",
            "context 75k",
            "context 80% · 80k / 100k"
        ], StderrLines);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("broken")]
    public async Task FailedProfileSwitch_LeavesTheLatchUntouched(string target)
    {
        // 'nope' is no profile; 'broken' resolves to a 200k window (35%) but its client cannot be built. Either way the
        // switch fails, the profile stays p, and the second 70% turn does not warn again.
        var handler = new Handler(Answer("one", 70_000), Answer("two", 70_000));
        IChatClient Clients(Profile profile) => profile.ModelId == "broken"
            ? throw new InvalidOperationException("no client for this profile")
            : new ChatCompletionsClient(new HttpClient(handler), profile);
        await using var repl = await CreateReplAsync(Clients, new StringReader($"one\n/profile {target}\ntwo\n/exit\n"), SwitchSettings(("broken", 200_000)));
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal("p", repl.CurrentProfileName);
        Assert.Contains(StderrLines, line => line.StartsWith($"Cannot switch to profile '{target}': ", StringComparison.Ordinal));
        Assert.Contains("Available profiles:", StdoutLines);
        Assert.Equal(
        [
            "context 70% · 70k / 100k",
            "warning: the context is 70% full (context.warnPercent is 60); type /handoff to continue in a fresh session",
            "context 70% · 70k / 100k"
        ], ContextLines);
        Assert.Equal(2, handler.Bodies.Count);
    }

    [Fact]
    public async Task ProfileSwitch_RearmsAgainstTheConfiguredWarnPercent()
    {
        // warnPercent 80: 85% warns on 100k; on 125k the fill is 68%, below 80 (though not below the default 60), so the
        // next 84% warns again.
        var settings = CreateSettings(window: 100_000, warnPercent: 80, extraProfiles: [("mid", 125_000)]);
        var handler = new Handler(Answer("one", 85_000), Answer("two", 105_000));
        await using var repl = await CreateReplAsync(handler, "one\n/profile mid\ntwo\n/exit\n", settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 85% · 85k / 100k",
            "warning: the context is 85% full (context.warnPercent is 80); type /handoff to continue in a fresh session",
            "context 84% · 105k / 125k",
            "warning: the context is 84% full (context.warnPercent is 80); type /handoff to continue in a fresh session"
        ], StderrLines);
    }

    [Fact]
    public async Task ProfileSwitch_ThatLandsExactlyOnWarnPercent_DoesNotRearm()
    {
        // 72% warns on 100k; on 120k the fill is exactly 60%, which is not below the threshold, so 65% does not warn.
        var handler = new Handler(Answer("one", 72_000), Answer("two", 78_000));
        await using var repl = await CreateReplAsync(handler, "one\n/profile exact\ntwo\n/exit\n", SwitchSettings(("exact", 120_000)));
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(
        [
            "context 72% · 72k / 100k",
            "warning: the context is 72% full (context.warnPercent is 60); type /handoff to continue in a fresh session",
            "context 65% · 78k / 120k"
        ], StderrLines);
    }

    [Fact]
    public async Task ProfileSwitch_ThatCannotBeRecorded_LeavesTheLatchUntouched()
    {
        // 70% warns on 100k; the switch to 200k (35%) fails at the session file, so the profile stays p and the second
        // 70% turn does not warn again.
        var handler = new Handler(Answer("one", 70_000), Answer("two", 70_000));
        await using var repl = await CreateReplAsync(handler, "one\n/profile wide\ntwo\n/exit\n", SwitchSettings(("wide", 200_000)));
        // By the first request the store holds the file (created by the first turn's mode event).
        handler.OnRequest = index =>
        {
            if (index == 0)
            {
                SessionStoreFaults.FailWrites(repl.Session.Store!, l => l.Contains("\"kind\":\"profile\""),
                    () => new IOException("disk full"));
            }
        };
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal("p", repl.CurrentProfileName);
        Assert.Contains($"cannot record profile switch in {repl.SessionFilePath}: disk full", StderrLines);
        Assert.Equal(
        [
            "context 70% · 70k / 100k",
            "warning: the context is 70% full (context.warnPercent is 60); type /handoff to continue in a fresh session",
            "context 70% · 70k / 100k"
        ], ContextLines);
        Assert.Equal(2, handler.Bodies.Count);
    }

    [Fact]
    public async Task ProfileSwitch_RearmsOnAnEstimatedFill()
    {
        // No request reports usage, so the fill is the estimate. On a 1,000-token window it warns; /profile to a
        // 1,000,000-token window puts it below 60% and re-arms; back on p, the next turn warns again.
        var settings = CreateSettings(window: 1_000, warnPercent: 60, extraProfiles: [("big", 1_000_000)]);
        var handler = new Handler(Answer("one"), Answer("two"));
        await using var repl = await CreateReplAsync(handler, "one\n/profile big\n/profile p\ntwo\n/exit\n", settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal("p", repl.CurrentProfileName);
        var lines = ContextLines;
        Assert.Equal(4, lines.Length);
        Assert.All(new[] { lines[0], lines[2] }, meter => Assert.Matches(@"^context ~\d+% · ~[\d.]+[kM]? / 1k \(estimate\)$", meter));
        Assert.All(new[] { lines[1], lines[3] }, warning =>
            Assert.Matches(@"^warning: the context is \d+% full \(context\.warnPercent is 60\); type /handoff to continue in a fresh session$", warning));
    }

    [Fact]
    public async Task Resume_ResetsTheReportedTokens_AndRearmsTheWarning()
    {
        var settings = CreateSettings(window: 100_000);
        string earlier;
        await using (var first = await CreateReplAsync(new Handler(Answer("first", 1_000)), "hi\n/exit\n", settings))
        {
            Assert.Equal(0, await first.RunAsync());
            earlier = first.Session.SessionId;
        }
        _stdout.GetStringBuilder().Clear();
        _stderr.GetStringBuilder().Clear();

        var handler = new Handler(Answer("one", 70_000), Answer("two", 70_000));
        await using var repl = await CreateReplAsync(handler, $"hi\n/resume {earlier}\n/context\nagain\n/exit\n", settings);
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
            "warning: the context is 70% full (context.warnPercent is 60); type /handoff to continue in a fresh session",
            "context 70% · 70k / 100k",
            "warning: the context is 70% full (context.warnPercent is 60); type /handoff to continue in a fresh session"
        ], ContextLines);
    }

    [Fact]
    public async Task History_AfterAConversation_IsWhatTheProviderReceived()
    {
        // DW-173 (Epic 11 retro F4): the history row against a count derived from the wire, not from the transcript.
        string notes = Path.Combine(Project, "notes.txt");
        File.WriteAllText(notes, "alpha line\nbeta line\ngamma line\n");
        const string finalAnswer = "The notes list alpha, beta and gamma, one per line.";
        var handler = new Handler(
            [ToolCall("r1", "Read", new { file_path = notes })],
            Answer("I read the notes."),
            Answer(finalAnswer));
        await using var repl = await CreateReplAsync(handler, "read the notes\nsummarize them in one sentence\n/context\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(3, handler.Bodies.Count);
        var messages = NonSystemWireMessages(handler.Bodies[^1]);
        // The last request carries both turns: the tool call, its result and the answers before the second prompt.
        Assert.Equal(["user", "assistant", "tool", "assistant", "user"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Contains("alpha line", messages[2].GetProperty("content").GetString());
        long expected = WireHistoryTokens(handler.Bodies[^1], finalAnswer);
        long lastPrompt = TokenEstimator.Estimate(messages[^1].GetProperty("content").GetString());
        Assert.True(expected > lastPrompt, $"{expected} <= {lastPrompt}");

        Assert.Equal([EstimatedCount(expected)], HistoryCounts);
    }

    [Fact]
    public async Task History_AfterResume_IsTheResumedSessionsWireHistory()
    {
        // DW-173 (Epic 11 retro F4): after /resume the history row counts the resumed session, not the replaced one.
        string notes = Path.Combine(Project, "notes.txt");
        File.WriteAllText(notes, "alpha line\nbeta line\ngamma line\n");
        const string earlierAnswer = "The notes list alpha, beta and gamma.";
        // The tool-call reply streams reasoning, so the expected count includes the replayed reasoning_content.
        var earlierHandler = new Handler(
            [Reasoning("I should read the notes before answering."), ToolCall("r1", "Read", new { file_path = notes })],
            Answer(earlierAnswer));
        string earlier;
        await using (var first = await CreateReplAsync(earlierHandler, "read the notes\n/exit\n"))
        {
            Assert.Equal(0, await first.RunAsync());
            earlier = first.Session.SessionId;
        }
        Assert.Equal(2, earlierHandler.Bodies.Count);
        var toolCallMessage = Assert.Single(NonSystemWireMessages(earlierHandler.Bodies[^1]), m => m.TryGetProperty("tool_calls", out _));
        Assert.Equal("I should read the notes before answering.", toolCallMessage.GetProperty("reasoning_content").GetString());
        long expected = WireHistoryTokens(earlierHandler.Bodies[^1], earlierAnswer);
        _stdout.GetStringBuilder().Clear();
        _stderr.GetStringBuilder().Clear();

        const string currentAnswer = "hi";
        var handler = new Handler(Answer(currentAnswer));
        await using var repl = await CreateReplAsync(handler, $"hello\n/context\n/resume {earlier}\n/context\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(earlier, repl.Session.SessionId);
        Assert.Single(handler.Bodies);
        long replaced = WireHistoryTokens(handler.Bodies[^1], currentAnswer);
        // A stale handoff (the replaced session's history after the resume) cannot pass.
        Assert.NotEqual(expected, replaced);
        Assert.Equal([EstimatedCount(replaced), EstimatedCount(expected)], HistoryCounts);
    }

    [Fact]
    public async Task FailedResume_KeepsTheReportedTokens()
    {
        await using var repl = await CreateReplAsync(new Handler(Answer("hello", 54_321)), $"hi\n/resume {Guid.NewGuid()}\n/context\n/exit\n");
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
        await using var repl = await CreateReplAsync(new Handler(), command + "\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(["Usage: /context", ""], StdoutLines[1..]);
        Assert.Empty(StderrLines);
    }

    [Fact]
    public async Task HelpListsContext()
    {
        await using var repl = await CreateReplAsync(new Handler(), "/help\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains(StdoutLines, line => line.StartsWith("  /context ", StringComparison.Ordinal));
        Assert.Empty(StderrLines);
    }

    [Fact]
    public async Task FailedTurn_PrintsNoMeter()
    {
        var handler = new FailingHandler();
        await using var repl = await CreateReplAsync(handler, "hi\n/exit\n");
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
        await using var repl = await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], terminal,
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "p",
            UserHomeOverride = Home, XdgConfigHomeOverride = Config });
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
        await using var repl = await CreateReplAsync(handler, "hi\n/exit\n", CreateSettings(hooks: hooks), hooks: new Hooks(_ => HookBlock("Rule violated")));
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
        await using var repl = await CreateReplAsync(handler, "hi\n/exit\n", CreateSettings(window: null, hooks: hooks),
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
        await using var repl = await CreateReplAsync(handler, "plan it\ny\n/exit\n", CreateSettings(window: null), AgentMode.Plan);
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
        await using var repl = await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(stdout, stderr),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "p",
            UserHomeOverride = Home, XdgConfigHomeOverride = Config });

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
        await using var repl = await CreateReplAsync(handler, "hi\n/context\nagain\n/context\nthird\n/exit\n", settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("context 42% · 54k / 128k", StderrLines);
        Assert.Contains("warning: the context is 42% full (context.warnPercent is 40); type /handoff to continue in a fresh session", StderrLines);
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
