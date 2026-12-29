using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using ProviderCallRecord = CodeNinja.Providers.ProviderCallRecord;
using CodeNinja.Session;
using CodeNinja.Tests.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class ModelMeterTests : IDisposable
{
    private const string Usage = """{"choices":[],"usage":{"prompt_tokens":1000,"prompt_tokens_details":{"cached_tokens":800},"completion_tokens":100}}""";
    private const string FirstBlock = """<runtime-usage round="1" last_input_tokens="1000" window_tokens="10000" cache_read_pct="80" estimated_api_usd="0.0018"/>""";
    private readonly string _root = Directory.CreateTempSubdirectory("cn-model-meter-").FullName;
    private readonly string? _previous = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private string Project => Path.Combine(_root, "project");
    private string User => Path.Combine(_root, "user");
    private string Sessions => SessionPaths.GetSessionFolder(Project, Path.Combine(User, "state"));
    private string Transcript => SessionFiles.Single(Sessions);

    public ModelMeterTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(User, "config", "codeninja"));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        foreach (var name in new[] { "a", "b", "c" })
        {
            File.WriteAllText(Path.Combine(Project, name + ".txt"), "private-result-" + name);
        }
        Configure();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _previous);
        Directory.Delete(_root, recursive: true);
    }

    private void Configure(string context = "{\"modelMeter\":true}", string protocol = "chat-completions") =>
        File.WriteAllText(Path.Combine(User, "config", "codeninja", "settings.json"), $$$"""
            {
              "context":{{{context}}}, "defaultProfile":"first", "jev":{"apiKey":""},
              "providers":{"fixture":{"endpoint":"https://invalid.example/v1","apiKey":"private-key","protocol":"{{{protocol}}}"}},
              "profiles":[
                {"name":"first","type":"main","provider":"fixture","model":"a","contextWindow":10000,
                 "pricing":{"version":1,"input":2,"cachedInput":0.5,"output":10}},
                {"name":"second","type":"main","provider":"fixture","model":"b","contextWindow":40000},
                {"name":"unknown","type":"main","provider":"fixture","model":"c"}
              ]
            }
            """);

    private async Task<ProgramHarness.Result> RunAsync(ResponsesHandler handler, string[] lines, params string[] args)
    {
        var run = await ProgramHarness.RunAsync(args, [..lines, "/exit"],
            p => Repl.CreateDefaultClient(p, new HashSet<string>(), handler), userRoot: User);
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.DoesNotContain("Error:", run.Stderr);
        Assert.DoesNotContain("runtime-usage", run.Stdout + run.Stderr);
        return run;
    }

    private object FileArgs(string name) => new { file_path = Path.Combine(Project, name + ".txt") };
    private static string Sse(string chunk, string usage = Usage) => $"data: {chunk}\n\ndata: {usage}\n\ndata: [DONE]\n\n";
    private string Read(string name, string usage = Usage) => Sse(FakeChatSse.ToolCall("Read", FileArgs(name), name, "tool_calls"), usage);
    private static string Answer() => Sse(FakeChatSse.Text("done"));
    private static string? Content(JsonElement message) => message.GetProperty("content").GetString();
    private static string[] Meters(ResponsesRequest request) => request.Messages()
        .Where(m => m.GetProperty("role").GetString() == "user" && Content(m)!.StartsWith("<runtime-usage ", StringComparison.Ordinal))
        .Select(m => Content(m)!).ToArray();

    [Fact]
    public async Task ParallelResultsHaveOneTrailingBlock_RetryKeepsIt_SecondRoundIncludesRepairUsage()
    {
        var batch = FakeChatSse.ToolCalls(("Read", FileArgs("a"), "a"), ("Read", FileArgs("b"), "b"), ("Read", FileArgs("c"), "c"));
        var invalid = FakeChatSse.ToolCall("UnknownTool", new { }, "invalid", "tool_calls");
        using var handler = ResponsesHandler.Streams(Sse(batch), Sse(invalid), Read("a"), Answer());
        await RunAsync(handler, ["private-prompt"]);
        Assert.Equal(4, handler.Requests.Count);
        var initial = handler.Requests[0];
        var second = handler.Requests[1];
        var final = handler.Requests[3];
        Assert.Empty(Meters(initial));
        var retry = handler.Requests[2].Messages();
        Assert.Equal(second.Messages().Select(m => m.GetRawText()), retry.SkipLast(1).Select(m => m.GetRawText()));
        Assert.Equal("system", retry[^1].GetProperty("role").GetString());
        Assert.Contains("case-sensitive", Content(retry[^1]));
        Assert.DoesNotContain(Content(retry[^1])!, final.Body);
        Assert.Equal([FirstBlock], Meters(second));
        Assert.Equal([FirstBlock, FirstBlock.Replace("round=\"1\"", "round=\"2\"").Replace("0.0018", "0.0054")], Meters(final));
        var messages = second.Messages();
        Assert.Equal(["system", "user", "assistant", "tool", "tool", "tool", "user"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(["a", "b", "c"], messages.Skip(3).Take(3).Select(m => m.GetProperty("tool_call_id").GetString()));
        Assert.Equal(FirstBlock, Content(messages[^1]));
        Assert.Equal(initial.Messages().Select(m => m.GetRawText()), messages.Take(2).Select(m => m.GetRawText()));
        Assert.Equal(messages.Select(m => m.GetRawText()), final.Messages().Take(messages.Count).Select(m => m.GetRawText()));
        Assert.All(handler.Requests, r => Assert.Equal(initial.Json().GetProperty("tools").GetRawText(), r.Json().GetProperty("tools").GetRawText()));
        var history = SessionFiles.Transcript(Transcript);
        Assert.Equal(["private-prompt"], Repl.ExtractPromptHistory(history));
        var stored = history.Where(m => m.Role == ChatRole.Tool).ToList();
        Assert.Equal(Meters(final), stored.Select(m => m.AdditionalProperties!["cn.runtimeUsage"]!.ToString()));
        Assert.Equal(messages.Skip(3).Take(3).Select(Content), stored[0].Contents.Cast<FunctionResultContent>().Select(r => r.Result!.ToString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChatTemplateRequiringAToolTail_RejectsTheOptInBlockWithoutReplayingTheTool(bool enabled)
    {
        if (!enabled) Configure("{}");
        using var handler = ResponsesHandler.Streams(Read("a"));
        handler.Enqueue(() => handler.Requests[^1].Messages()[^1].GetProperty("role").GetString() == "tool"
            ? ResponsesHandler.Sse(Answer())
            : ResponsesHandler.Status(400, "expected tool result at end of batch"));
        var run = await ProgramHarness.RunAsync(["-p", "read a.txt"],
            clientFactory: p => Repl.CreateDefaultClient(p, new HashSet<string>(), handler), userRoot: User);
        Assert.Equal(enabled ? 1 : 0, run.ExitCode);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Single(SessionFiles.Transcript(Transcript), m => m.Role == ChatRole.Tool);
        if (enabled)
        {
            Assert.Equal([FirstBlock], Meters(handler.Requests[1]));
            Assert.Contains("expected tool result at end of batch", run.Stderr);
        }
    }

    [Fact]
    public async Task ResumeReplaysExactPrefix_ProfileSwitchAndMissingUsageCannotReuseLastWindowOrCounts_OptOutStopsProjection()
    {
        using var handler = ResponsesHandler.Streams(Read("a"), Answer(), Read("b"), Answer(), Read("c", "{\"choices\":[]}"), Answer(), Read("a"), Answer());
        await RunAsync(handler, ["private-prompt"]);
        var prefix = handler.Requests[1].Messages();
        var id = SessionFiles.IdOf(Transcript);
        await RunAsync(handler, ["/profile second", "again", "/profile unknown", "one more"], "--resume", id);
        Assert.Equal(6, handler.Requests.Count);
        Assert.Equal(prefix.Select(m => m.GetRawText()), handler.Requests[2].Messages().Take(prefix.Count).Select(m => m.GetRawText()));
        var second = """<runtime-usage round="1" last_input_tokens="1000" window_tokens="40000" cache_read_pct="80" estimated_api_usd="?"/>""";
        var unknown = """<runtime-usage round="1" last_input_tokens="?" window_tokens="?" cache_read_pct="?" estimated_api_usd="?"/>""";
        Assert.Equal([FirstBlock, second], Meters(handler.Requests[3]));
        Assert.Equal([FirstBlock, second, unknown], Meters(handler.Requests[5]));
        Configure("{\"modelMeter\":false}");
        await RunAsync(handler, ["after opt out"], "--resume", id);
        Assert.Equal(8, handler.Requests.Count);
        Assert.All(handler.Requests.Skip(6), request => Assert.Empty(Meters(request)));
        Assert.Equal(3, SessionFiles.Transcript(Transcript).Count(m => m.AdditionalProperties?.ContainsKey("cn.runtimeUsage") == true));
    }

    [Fact]
    public async Task ResumeWithMissingLedgerKeepsOldBlockButCannotClaimCompleteCacheOrCost()
    {
        using var handler = ResponsesHandler.Streams(Read("a"), Answer(), Read("b"), Answer());
        await RunAsync(handler, ["inspect a.txt"]);
        var transcript = Transcript;
        File.Delete(Path.ChangeExtension(transcript, ".usage"));
        await RunAsync(handler, ["inspect b.txt"], "--resume", SessionFiles.IdOf(transcript));

        Assert.Equal([FirstBlock], Meters(handler.Requests[2]));
        const string incomplete = """<runtime-usage round="1" last_input_tokens="1000" window_tokens="10000" cache_read_pct="?" estimated_api_usd="?"/>""";
        Assert.Equal([FirstBlock, incomplete], Meters(handler.Requests[3]));
    }

    [Fact]
    public async Task ResumeSkipsMalformedMeterMetadataInsteadOfPromotingItToText()
    {
        using var handler = ResponsesHandler.Streams(Read("a"), Answer(), Answer());
        await RunAsync(handler, ["inspect a.txt"]);
        var transcript = Transcript;
        var original = File.ReadAllText(transcript);
        Assert.Contains("last_input_tokens", original);
        File.WriteAllText(transcript, original.Replace("last_input_tokens", "arbitrary text"));
        await RunAsync(handler, ["next"], "--resume", SessionFiles.IdOf(transcript));
        Assert.Empty(Meters(handler.Requests[2]));
        Assert.DoesNotContain("arbitrary text", handler.Requests[2].Body);
        Assert.Contains("private-result-a", handler.Requests[2].Body);
    }

    [Fact]
    public async Task DefaultsAndExplicitOffHaveUnchangedWireAndConversationContent()
    {
        async Task<(string[] Requests, string[] Transcript)> Capture(string context)
        {
            Configure(context);
            using var handler = ResponsesHandler.Streams(Read("a"), Answer());
            var run = await RunAsync(handler, ["private-prompt", "/context"]);
            Assert.Contains("context 10%", run.Stderr);
            Assert.Equal(2, handler.Requests.Count);
            Assert.All(handler.Requests, r => Assert.DoesNotContain("runtime-usage", r.Body));
            var file = SessionFiles.Latest(Sessions);
            Assert.DoesNotContain("cn.runtimeUsage", File.ReadAllText(file));
            var stored = SessionFiles.Lines(file).Where(l => l.GetProperty("t").GetString() == "msg")
                .Select(l => l.GetProperty("msg").GetProperty("contents").GetRawText()).ToArray();
            Assert.Equal(4, stored.Length);
            return (handler.Requests.Select(r => r.Body).ToArray(), stored);
        }

        var defaults = await Capture("{}");
        var off = await Capture("{\"modelMeter\":false}");
        Assert.Equal(defaults.Requests, off.Requests);
        Assert.Equal(defaults.Transcript, off.Transcript);
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("fork")]
    public async Task ChildAndParentSeeOnlyOwnWindowInputCacheShareAndCost(string context)
    {
        var spawn = FakeChatSse.ToolCall("Agent", new { description = "delegate", prompt = "inspect", model = "second", context }, "spawn", "tool_calls");
        const string childUsage = """{"choices":[],"usage":{"prompt_tokens":3000,"prompt_tokens_details":{"cached_tokens":0},"completion_tokens":10,"cost_usd":0.05}}""";
        using var handler = ResponsesHandler.Streams(Read("b"), Sse(spawn), Read("a", childUsage), Answer(), Answer());
        var run = await RunAsync(handler, ["delegate", "/context"]);
        Assert.Contains("context 10%", run.Stderr);
        Assert.Equal(5, handler.Requests.Count);
        string[] inherited = context == "fork" ? [FirstBlock] : [];
        Assert.Equal(inherited, Meters(handler.Requests[2]));
        const string child = """<runtime-usage round="1" last_input_tokens="3000" window_tokens="40000" cache_read_pct="0" estimated_api_usd="0.05"/>""";
        Assert.Equal([..inherited, child], Meters(handler.Requests[3]));
        Assert.Equal([FirstBlock, FirstBlock.Replace("round=\"1\"", "round=\"2\"").Replace("0.0018", "0.0036")], Meters(handler.Requests[4]));
    }

    [Theory]
    [InlineData("responses")]
    [InlineData("anthropic")]
    public async Task SignedReasoningAndMatchingResultsPrecedeSeparateMetadata(string protocol)
    {
        Configure(protocol: protocol);
        string Stream(string name) => protocol == "anthropic" ? AnthropicFixtures.Read(name, Project) : ResponsesFixtures.Read(name, Project);
        using var handler = ResponsesHandler.Streams(Stream("tool-loop-1"), Stream("answer"));
        await RunAsync(handler, ["read a.txt"]);
        Assert.Equal(2, handler.Requests.Count);
        Assert.DoesNotContain("runtime-usage", handler.Requests[0].Body);
        var followUp = handler.Requests[1];
        JsonElement block;
        if (protocol == "anthropic")
        {
            Assert.Equal(["user:text", "assistant:thinking,tool_use", "user:tool_result,text"], followUp.Shape());
            Assert.True(JsonElement.DeepEquals(Assert.Single(AnthropicFixtures.ThinkingBlocks(Stream("tool-loop-1"))), Assert.Single(followUp.Blocks("thinking"))));
            Assert.Equal(Assert.Single(followUp.Blocks("tool_use")).GetProperty("id").GetString(), Assert.Single(followUp.Blocks("tool_result")).GetProperty("tool_use_id").GetString());
            block = followUp.Messages()[^1].GetProperty("content")[1];
        }
        else
        {
            var input = followUp.Input();
            Assert.Equal(["message", "reasoning", "function_call", "function_call_output", "message"], input.Select(i => i.GetProperty("type").GetString()));
            Assert.NotEmpty(input[1].GetProperty("encrypted_content").GetString()!);
            Assert.Equal(input[2].GetProperty("call_id").GetString(), input[3].GetProperty("call_id").GetString());
            Assert.Equal("user", input[4].GetProperty("role").GetString());
            block = Assert.Single(input[4].GetProperty("content").EnumerateArray());
            Assert.Equal("input_text", block.GetProperty("type").GetString());
        }
        Assert.StartsWith("<runtime-usage round=\"1\" last_input_tokens=\"1200\" window_tokens=\"10000\"", block.GetProperty("text").GetString());
    }

    [Fact]
    public async Task GoalCheckReplaysTheFrozenPrefixButCannotCreateAnotherMeter()
    {
        using var handler = ResponsesHandler.Streams(Read("a"), Answer(), Sse(FakeChatSse.Text("""{"verdict":"met","reason":"read"}""")));
        await RunAsync(handler, ["/goal read a.txt"]);
        Assert.Equal(3, handler.Requests.Count);
        var main = handler.Requests[1].Messages();
        var check = handler.Requests[2];
        Assert.Equal(main.Select(m => m.GetRawText()), check.Messages().Take(main.Count).Select(m => m.GetRawText()));
        Assert.Equal([FirstBlock], Meters(check));
    }

    [Fact]
    public async Task SettingIsBooleanLayeredAndTakesEffectNextStart()
    {
        var key = SettingsEditor.Require("context.modelMeter");
        Assert.False(key.Live);
        Assert.Equal("false", key.Default);
        var enabled = new Settings(Context: new ContextSettings(ModelMeter: true));
        var warnings = new Settings(Context: new ContextSettings(WarnPercent: 50));
        Assert.True(SettingsLoader.MergeSettings(enabled, warnings).Context!.ModelMeter);
        Assert.False(SettingsLoader.MergeSettings(enabled, new Settings(Context: new ContextSettings(ModelMeter: false))).Context!.ModelMeter);
        using var handler = ResponsesHandler.Streams(Read("a"), Answer(), Read("b"), Answer());
        var run = await RunAsync(handler, ["/config context.modelMeter false", "private-prompt"]);
        Assert.Contains("Applies from the next start.", run.Stdout);
        Assert.Equal([FirstBlock], Meters(handler.Requests[1]));
        await RunAsync(handler, ["private-prompt"]);
        Assert.Empty(Meters(handler.Requests[3]));
        Configure("{\"modelMeter\":\"true\"}");
        Assert.Throws<CodeNinja.Exceptions.SettingsValidationException>(() =>
            SettingsLoader.LoadAndValidateSettingsFile(Path.Combine(User, "config", "codeninja", "settings.json")));
    }

    [Fact]
    public void MaximaAndTinyCostsStayBoundedAndInvariant()
    {
        var prior = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var ledger = new UsageLedger("agent");
            var call = new ProviderCallRecord("secret-model", "ok", "stop", long.MaxValue, long.MaxValue / 8, 1, null);
            ledger.Record(new Profile("private-profile"), call with { ReportedCostUsd = decimal.MaxValue });
            var snapshot = ledger.ForAgent("agent");
            var block = ModelMeterChatClient.Format(int.MaxValue, int.MaxValue, snapshot);
            Assert.InRange(Encoding.UTF8.GetByteCount(block), 1, 256);
            Assert.Equal("""<runtime-usage round="2147483647" last_input_tokens="9223372036854775807" window_tokens="2147483647" cache_read_pct="12.5" estimated_api_usd="79228162514264337593543950335"/>""", block);
            var tiny = snapshot with { Cost = new UsageSum(0.0000000000000000000000000001m, 1) };
            Assert.EndsWith("estimated_api_usd=\"0.0000000000000000000000000001\"/>", ModelMeterChatClient.Format(1, null, tiny));
        }
        finally
        {
            CultureInfo.CurrentCulture = prior;
        }
    }
}
