using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tests.Providers;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class CommandLineUsageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-cli-usage-").FullName;
    private readonly string? _previous = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private string Project => Path.Combine(_root, "project");
    private string User => Path.Combine(_root, "user");
    private string Sessions => SessionPaths.GetSessionFolder(Project, Path.Combine(User, "state"));
    private string Transcript => SessionFiles.Single(Sessions);
    private string Sidecar => Path.ChangeExtension(Transcript, ".usage");
    private const string Usage = """{"choices":[],"usage":{"prompt_tokens":1000,"prompt_tokens_details":{"cached_tokens":800,"cache_write_tokens":0},"completion_tokens":100,"completion_tokens_details":{"reasoning_tokens":50}}}""";

    public CommandLineUsageTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(User, "config", "codeninja"));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        WriteSettings(2);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _previous);
        Directory.Delete(_root, recursive: true);
    }

    private void WriteSettings(int multiplier) => File.WriteAllText(Path.Combine(User, "config", "codeninja", "settings.json"), $$$"""
        {
          "defaultProfile":"first", "jev":{"apiKey":""},
          "providers":{"gateway":{"endpoint":"https://invalid.example/v1","apiKey":"private-api-key"}},
          "profiles":[
            {"name":"first","type":"main","provider":"gateway","model":"a","contextWindow":10000,
             "pricing":{"version":1,"input":2,"cachedInput":0.5,"output":10}},
            {"name":"second","type":"main","provider":"gateway","model":"b",
             "pricing":{"version":{{{multiplier}}},"input":{{{multiplier * 2}}},"cachedInput":1,"output":20}},
            {"name":"other","type":"main","provider":"gateway","model":"c"}
          ]
        }
        """);

    private Task<ProgramHarness.Result> RunAsync(ResponsesHandler handler, string[]? lines, params string[] args) =>
        ProgramHarness.RunAsync(args, lines,
            profile => new ChatCompletionsClient(new HttpClient(handler, disposeHandler: false), profile, disposeHttpClient: true),
            userRoot: User);

    private static string Sse(string chunk, string usage = Usage) => $"data: {chunk}\n\ndata: {usage}\n\ndata: [DONE]\n\n";
    private static string Answer(string text = "private-answer") => Sse(FakeChatSse.Text(text));
    private static string[] Rows(string stdout) => stdout.Split('\n').Select(l => Regex.Replace(l.Trim(), @"\s+", " "))
        .Where(l => l.StartsWith("Main ", StringComparison.Ordinal) || l.StartsWith("Children ", StringComparison.Ordinal) || l.StartsWith("Total ", StringComparison.Ordinal)).ToArray();

    [Fact]
    public async Task EmptyUsageAndInvalidArgumentsDoNotStartAConversation()
    {
        using var handler = ResponsesHandler.Streams();
        var run = await RunAsync(handler, ["/usage", "/usage bad", "/exit"]);
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Contains("No usage recorded for this session.", run.Stdout);
        Assert.Contains("Usage: /usage", run.Stdout);
        Assert.Empty(handler.Requests);
        Assert.Empty(SessionFiles.All(Sessions));
    }

    [Fact]
    public async Task ProfileSwitchResumeAndClear_KeepOriginalPricesAndDoNotReplayOrMutateTheTranscript()
    {
        using var handler = ResponsesHandler.Streams(Answer(), Answer(), Answer());
        var run = await RunAsync(handler, ["private-question", "/usage", "/profile second", "again", "/usage", "/exit"]);
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("Total 1 1000 100 800 0 80% $0.0018", Rows(run.Stdout));
        Assert.Contains("Main 2 2000 200 1600 0 80% $0.0054", Rows(run.Stdout));
        Assert.DoesNotContain("/usage", handler.Requests[1].Body);
        Assert.DoesNotContain("pricing", handler.Requests[1].Body);
        Assert.DoesNotContain("private-", File.ReadAllText(Sidecar));
        Assert.DoesNotContain("/usage", File.ReadAllText(Transcript));
        Assert.Equal(4, SessionFiles.Transcript(Transcript).Count);
        var transcript = File.ReadAllText(Transcript);
        var accounting = File.ReadAllText(Sidecar);
        var id = SessionFiles.IdOf(Transcript);
        WriteSettings(3);
        run = await RunAsync(handler, ["/usage", "/usage", "/exit"], "--resume", id);
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(2, Rows(run.Stdout).Count(row => row == "Total 2 2000 200 1600 0 80% $0.0054"));
        Assert.Equal(transcript, File.ReadAllText(Transcript));
        Assert.Equal(accounting, File.ReadAllText(Sidecar));
        run = await RunAsync(handler, ["one more", "/usage", "/clear", "/usage", "/exit"], "--resume", id);
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Contains("Total 3 3000 300 2400 0 80% $0.0094", Rows(run.Stdout));
        Assert.Contains("No usage recorded for this session.", run.Stdout);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task MixedAndMissingDataUseKnownSubtotalsAndNeverInventAZeroOrPercentage()
    {
        const string missing = """{"choices":[],"usage":{"completion_tokens":25}}""";
        using var handler = ResponsesHandler.Streams(Sse(FakeChatSse.Text("unknown"), missing), Answer());
        var run = await RunAsync(handler, ["first", "/usage", "next", "/usage", "/exit"]);
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Contains("Total 1 ? 25 ? ? ? ?", Rows(run.Stdout));
        Assert.Contains("Total 2 1000* 125 800* 0* 80%* $0.0018*", Rows(run.Stdout));
        Assert.Contains("* known subtotal", run.Stdout);
        Assert.Contains("Estimated API cost covers 1 of 2 calls", run.Stdout);
        Assert.DoesNotContain("$0.00 ", run.Stdout);
    }

    [Fact]
    public async Task ChildrenUseTheirOwnRates_CombinedCacheShareUsesPairedTotals()
    {
        var spawn = FakeChatSse.ToolCall("Agent", new { description = "delegate", prompt = "inspect", model = "second" }, finishReason: "tool_calls");
        const string childUsage = """{"choices":[],"usage":{"prompt_tokens":3000,"prompt_tokens_details":{"cached_tokens":0,"cache_write_tokens":0},"completion_tokens":10}}""";
        using var handler = ResponsesHandler.Streams(Sse(spawn), Sse(FakeChatSse.Text("child"), childUsage), Answer());
        var run = await RunAsync(handler, ["delegate", "/usage", "/exit"]);
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("Main 2 2000 200 1600 0 80% $0.0036", Rows(run.Stdout));
        Assert.Contains("Children 1 3000 10 0 0 0% $0.0122", Rows(run.Stdout));
        Assert.Contains("Total 3 5000 210 1600 0 32% $0.0158", Rows(run.Stdout));
        Assert.Single(Directory.GetFiles(Sessions, "*.usage"));
        Assert.Contains("context 10%", run.Stderr);
    }

    [Fact]
    public async Task OneShotRepairHasOneUsageEventPerRequestAndNoSecretOrBodiesInTheLedger()
    {
        var invalid = FakeChatSse.ToolCall("NoSuchTool", new { text = "private-tool-input" }, finishReason: "tool_calls");
        using var handler = ResponsesHandler.Streams(Sse(invalid), Answer());
        var run = await RunAsync(handler, null, "-p", "private-question", "--output-format", "jsonl");
        Assert.True(run.ExitCode == 0, run.Stderr);
        var events = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonElement.Parse(l)).ToArray();
        Assert.Equal(["start", "usage", "usage", "assistant", "result"], events.Select(e => e.GetProperty("type").GetString()));
        var usage = events[1..3];
        Assert.Equal(["turn", "repair"], usage.Select(e => e.GetProperty("purpose").GetString()));
        Assert.All(usage, line =>
        {
            Assert.Equal(0.0018m, line.GetProperty("costUsd").GetDecimal());
            Assert.Equal(1, line.GetProperty("rateVersion").GetInt32());
            Assert.Equal(0, line.GetProperty("cacheWriteTokens").GetInt64());
            Assert.Equal("first", line.GetProperty("profile").GetString());
            Assert.Equal("gateway", line.GetProperty("provider").GetString());
        });
        var ids = usage.Select(line => line.GetProperty("requestId").GetGuid()).ToArray();
        Assert.NotEqual(ids[0], ids[1]);
        Assert.Equal(ids, SessionFiles.Lines(Sidecar).Select(line => line.GetProperty("requestId").GetGuid()));
        Assert.DoesNotContain("private-", File.ReadAllText(Sidecar));
    }

    [Fact]
    public async Task InvalidProviderCountsAreUnknownInBothJsonlAndTheLedger()
    {
        const string negative = """{"choices":[],"usage":{"prompt_tokens":-1,"completion_tokens":12,"prompt_tokens_details":{"cached_tokens":-1,"cache_write_tokens":-1}}}""";
        using var handler = ResponsesHandler.Streams(Sse(FakeChatSse.Text("answer"), negative));
        var run = await RunAsync(handler, null, "-p", "question", "--output-format", "jsonl");
        Assert.True(run.ExitCode == 0, run.Stderr);
        var events = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonElement.Parse(l));
        var usage = Assert.Single(events, e => e.GetProperty("type").GetString() == "usage");
        var saved = Assert.Single(SessionFiles.Lines(Sidecar));
        foreach (var key in new[] { "inputTokens", "cachedInputTokens", "cacheWriteTokens", "costUsd" })
        {
            Assert.Equal(JsonValueKind.Null, saved.GetProperty(key).ValueKind);
            Assert.Equal(JsonValueKind.Null, usage.GetProperty(key).ValueKind);
        }
        Assert.Equal(12, usage.GetProperty("outputTokens").GetInt64());
    }

    [Fact]
    public async Task FailureWithReportedUsageIsRecordedOnceAndNoErrorReachesTheLedger()
    {
        const string failure = """{"error":{"message":"private-error"},"usage":{"prompt_tokens":133,"completion_tokens":19,"cost_usd":0.0025}}""";
        using var handler = ResponsesHandler.Streams($"data: {failure}\n\n");
        var run = await RunAsync(handler, null, "-p", "private-question", "--output-format", "jsonl");
        Assert.Equal(1, run.ExitCode);
        var events = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonElement.Parse(l)).ToArray();
        Assert.Equal(["start", "usage", "error"], events.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal("error", events[1].GetProperty("outcome").GetString());
        Assert.Equal(0.0025m, events[1].GetProperty("costUsd").GetDecimal());
        Assert.Equal(JsonValueKind.Null, events[1].GetProperty("rateVersion").ValueKind);
        Assert.Equal(JsonValueKind.Null, events[1].GetProperty("cacheWriteTokens").ValueKind);
        Assert.Equal(133, Assert.Single(SessionFiles.Lines(Sidecar)).GetProperty("inputTokens").GetInt64());
        Assert.DoesNotContain("private-", File.ReadAllText(Sidecar));
        run = await RunAsync(handler, ["/usage", "/exit"], "--resume");
        Assert.Contains("Total 1 133 19 ? ? ? $0.0025", Rows(run.Stdout));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task FailedStreamCountsTowardUsageButDoesNotReplaceTheContextMeter()
    {
        const string failure = """{"error":{"message":"failed"},"usage":{"prompt_tokens":9000,"completion_tokens":10,"cost_usd":0.01}}""";
        using var handler = ResponsesHandler.Streams(Answer(), $"data: {failure}\n\n");
        var run = await RunAsync(handler, ["first", "again", "/context", "/usage", "/context", "/exit"]);
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("Total 2 10000 110 800* 0* 80%* $0.0118", Rows(run.Stdout));
        var fills = run.Stdout.Split('\n').Where(l => l.Contains("provider-reported prompt tokens", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, fills.Length);
        Assert.Equal(fills[0], fills[1]);
        Assert.Contains("1,000", fills[0]);
        Assert.Contains("10.0%", fills[0]);
    }

    [Fact]
    public async Task PlainOneShotStaysPlain_AndMissingLedgerRemainsVisibleAfterResume()
    {
        using var handler = ResponsesHandler.Streams(Answer(), Answer());
        var run = await RunAsync(handler, null, "-p", "question");
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("private-answer", run.Stdout.Trim());
        File.Delete(Sidecar);
        run = await RunAsync(handler, ["/usage", "next", "/exit"], "--resume");
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Contains("Historical coverage incomplete", run.Stdout);
        run = await RunAsync(handler, ["/usage", "/exit"], "--resume");
        Assert.Contains("Historical coverage incomplete", run.Stdout);
        Assert.Contains("Total 1 1000* 100* 800* 0* 80%* $0.0018*", Rows(run.Stdout));
    }
}
