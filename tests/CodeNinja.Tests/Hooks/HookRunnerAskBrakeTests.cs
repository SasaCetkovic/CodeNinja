using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Jev;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Hooks;

/// <summary>Proves <see cref="HookRunner"/> applies the ask brake one way only: an asked-then-allowed PreToolUse may become a deny.</summary>
public sealed class HookRunnerAskBrakeTests
{
    private const string AskOutput =
        "{\"hookSpecificOutput\":{\"permissionDecision\":\"ask\",\"permissionDecisionReason\":\"Confirm deploy\"}}";

    private sealed class Executor(Func<string, string> stdout) : IHookProcessExecutor
    {
        public List<string> Commands { get; } = [];

        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            lock (Commands) Commands.Add(command);
            return Task.FromResult(new HookProcessOutput(0, stdout(command), string.Empty, false, TimeSpan.FromMilliseconds(1)));
        }
    }

    private static HookSettings Pre(string? askDefault, params string[] commands) => new(
        AskDefault: askDefault,
        PreToolUse: [new(Matcher: "Bash", Hooks: commands.Select(c => new HookCommandEntry(Command: c)).ToList())]);

    private static HookContext Context(string command = "./deploy.sh --prod") => new(
        SessionId: "s",
        TranscriptPath: "/tmp/s.jsonl",
        Cwd: Path.GetTempPath(),
        ToolName: "Bash",
        ToolInput: new Dictionary<string, object?> { ["command"] = JsonSerializer.SerializeToElement(command) });

    private static (HookRunner Runner, RecordingJevClient Client, CapturingJevDiagnostics Diagnostics) Create(
        HookSettings settings, Func<string, string> stdout, RecordingJevClient? client = null)
    {
        client ??= RecordingJevClient.Answering(JevAskBrakeTests.Result(0.9));
        var diagnostics = new CapturingJevDiagnostics();
        var brake = new JevAskBrake(new JevDecisions(client, new JevSettings(ApiKey: "", Enabled: true), diagnostics));
        return (new HookRunner(settings, new Executor(stdout), askBrake: brake), client, diagnostics);
    }

    private static string Decision(string decision, string reason) =>
        $"{{\"hookSpecificOutput\":{{\"permissionDecision\":\"{decision}\",\"permissionDecisionReason\":\"{reason}\"}}}}";

    [Theory]
    [InlineData(null)]
    [InlineData("allow")]
    [InlineData("ALLOW")]
    public async Task AskResolvedToAllow_ConfidentRisky_BecomesDeny_WithJevReason(string? askDefault)
    {
        var (runner, client, diagnostics) = Create(Pre(askDefault, "ask"), _ => AskOutput);

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.True(result.IsBlocked);
        Assert.Equal(HookDecision.Deny, result.EffectiveDecision);
        Assert.Equal(HookDecision.Ask, result.RawDecision);
        Assert.Equal(AskBrakePoint.DenyReason("Confirm deploy"), result.Reason);
        Assert.EndsWith(" Hook reason: Confirm deploy", result.Reason);
        Assert.Single(result.Results);

        var (state, questions) = Assert.Single(client.Requests);
        Assert.Equal("risky", Assert.Single(questions).Id);
        Assert.Equal("{\"tool\":\"Bash\",\"hookReason\":\"Confirm deploy\",\"input\":{\"command\":\"./deploy.sh --prod\"}}", state);
        Assert.Equal("hook.askBrake", diagnostics.Single().Point);
    }

    [Fact]
    public async Task EventName_IsMatchedCaseInsensitively()
    {
        var (runner, client, _) = Create(Pre(null, "ask"), _ => AskOutput);

        Assert.True((await runner.RunHooksAsync("pretooluse", Context())).IsBlocked);
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task HookReason_IsTheFirstNonBlankAskReason_InConfigOrder()
    {
        var (runner, client, _) = Create(Pre(null, "allow", "blank", "first", "second"), command => command switch
        {
            "allow" => Decision("allow", "allowed"),
            "blank" => Decision("ask", "  "),
            "first" => Decision("ask", "First reason"),
            _ => Decision("ask", "Second reason")
        });

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.Equal(AskBrakePoint.DenyReason("First reason"), result.Reason);
        using var doc = JsonDocument.Parse(Assert.Single(client.Requests).State);
        Assert.Equal("First reason", doc.RootElement.GetProperty("hookReason").GetString());
    }

    [Fact]
    public async Task AskWithoutReason_ConfidentRisky_DeniesWithoutHookReasonSuffix()
    {
        var (runner, client, _) = Create(Pre(null, "ask"), _ => "{\"hookSpecificOutput\":{\"permissionDecision\":\"ask\"}}");

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.True(result.IsBlocked);
        Assert.Equal(AskBrakePoint.DenyReason(null), result.Reason);
        Assert.DoesNotContain("Hook reason:", result.Reason);
        using var doc = JsonDocument.Parse(Assert.Single(client.Requests).State);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("hookReason").ValueKind);
    }

    [Theory]
    [InlineData("deny")]
    [InlineData("DENY")]
    public async Task AskDefaultDeny_NeverConsultsJev_AndDeniesWithTheHookReason(string askDefault)
    {
        var (runner, client, diagnostics) = Create(Pre(askDefault, "ask"), _ => AskOutput);

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.True(result.IsBlocked);
        Assert.Equal("Confirm deploy", result.Reason);
        Assert.Empty(client.Requests);
        Assert.Empty(diagnostics.Events);
    }

    [Fact]
    public async Task AskDefaultDeny_WithoutReason_KeepsTodaysDefaultReason()
    {
        var (runner, client, _) = Create(Pre("deny", "ask"), _ => "{\"hookSpecificOutput\":{\"permissionDecision\":\"ask\"}}");

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.Equal("Default ask action is deny", result.Reason);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task RawDeny_NeverConsultsJev_AndKeepsTheHookDenyReason()
    {
        // A client answering "safe" proves nothing can turn a deny into an allow.
        var safe = RecordingJevClient.Answering(JevAskBrakeTests.Result(0.01));
        var (runner, client, diagnostics) = Create(Pre(null, "deny", "ask"),
            command => command == "deny" ? Decision("deny", "Never deploy") : AskOutput, safe);

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.True(result.IsBlocked);
        Assert.Equal(HookDecision.Deny, result.RawDecision);
        Assert.Equal("Never deploy", result.Reason);
        Assert.Empty(client.Requests);
        Assert.Empty(diagnostics.Events);
    }

    [Theory]
    [InlineData("{\"hookSpecificOutput\":{\"permissionDecision\":\"allow\"}}")]
    [InlineData("{}")]
    public async Task AllowOrNoDecision_NeverConsultsJev(string stdout)
    {
        var (runner, client, _) = Create(Pre(null, "hook"), _ => stdout);

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.False(result.IsBlocked);
        Assert.Null(result.Reason);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task PostToolUseAsk_NeverConsultsJev_AndIsUnchanged()
    {
        var settings = new HookSettings(PostToolUse: [new(Matcher: "Bash", Hooks: [new(Command: "post")])]);
        var (runner, client, diagnostics) = Create(settings, _ => AskOutput);
        var unbraked = new HookRunner(settings, new Executor(_ => AskOutput));

        var result = await runner.RunHooksAsync("PostToolUse", Context());
        var expected = await unbraked.RunHooksAsync("PostToolUse", Context());

        Assert.Equal(expected.RawDecision, result.RawDecision);
        Assert.Equal(expected.EffectiveDecision, result.EffectiveDecision);
        Assert.Equal(expected.Reason, result.Reason);
        Assert.False(result.IsBlocked);
        Assert.Empty(client.Requests);
        Assert.Empty(diagnostics.Events);
    }

    [Theory]
    [InlineData(0.6)] // low confidence
    [InlineData(0.1)] // confident safe
    public async Task NotConfidentlyRisky_LeavesAllow(double risky)
    {
        var (runner, client, _) = Create(Pre(null, "ask"), _ => AskOutput, RecordingJevClient.Answering(JevAskBrakeTests.Result(risky)));

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.False(result.IsBlocked);
        Assert.Equal(HookDecision.Allow, result.EffectiveDecision);
        Assert.Null(result.Reason);
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task ThrowingClient_LeavesAllow()
    {
        var (runner, client, diagnostics) = Create(Pre(null, "ask"), _ => AskOutput,
            RecordingJevClient.Throwing(new JevException("overloaded", 529)));

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.False(result.IsBlocked);
        Assert.Single(client.Requests);
        Assert.Equal(JevFallbackReasons.HttpError, diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task AskWithUpdatedInput_ConfidentRisky_IsBlocked_KeepingTheOtherFields()
    {
        var (runner, client, _) = Create(Pre(null, "ask"), _ =>
            "{\"hookSpecificOutput\":{\"permissionDecision\":\"ask\",\"permissionDecisionReason\":\"Confirm deploy\"," +
            "\"updatedInput\":{\"command\":\"./deploy.sh --dry-run\"},\"additionalContext\":\"ctx\"}}");

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.True(result.IsBlocked);
        Assert.Equal(HookDecision.Ask, result.RawDecision);
        Assert.Equal("./deploy.sh --dry-run", result.UpdatedInput!.Value.GetProperty("command").GetString());
        Assert.Equal("ctx", result.AdditionalContext);
        Assert.Single(result.Results);
        using var doc = JsonDocument.Parse(Assert.Single(client.Requests).State);
        Assert.Equal("./deploy.sh --dry-run", doc.RootElement.GetProperty("input").GetProperty("command").GetString());
    }

    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var cancelling = new RecordingJevClient((_, _, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(JevAskBrakeTests.Result(0.9));
        });
        var (runner, _, _) = Create(Pre(null, "ask"), _ => AskOutput, cancelling);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunHooksAsync("PreToolUse", Context(), cts.Token));
    }

    [Fact]
    public async Task NoBrake_KeepsTodaysBehavior()
    {
        var runner = new HookRunner(Pre(null, "ask"), new Executor(_ => AskOutput));

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.False(result.IsBlocked);
        Assert.Equal(HookDecision.Ask, result.RawDecision);
        Assert.Null(result.Reason);
    }
}
