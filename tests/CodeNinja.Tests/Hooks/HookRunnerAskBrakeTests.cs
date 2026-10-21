using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Exceptions;
using CodeNinja.Hooks;
using CodeNinja.Tests.Search;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Hooks;

/// <summary>
/// Proves <see cref="HookRunner"/> applies the ask brake one way only: an asked-then-allowed PreToolUse may become a deny,
/// and nothing else consults Jev or changes.
/// </summary>
public sealed class HookRunnerAskBrakeTests
{
    private const string AskOutput =
        "{\"hookSpecificOutput\":{\"permissionDecision\":\"ask\",\"permissionDecisionReason\":\"Confirm deploy\"}}";

    private sealed class Executor(Func<string, string> stdout) : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new HookProcessOutput(0, stdout(command), string.Empty, false, TimeSpan.FromMilliseconds(1)));
    }

    private static HookSettings Pre(string? askDefault, params string[] commands) => new(
        AskDefault: askDefault,
        PreToolUse: [new(Matcher: "Bash", Hooks: commands.Select(c => new HookCommandEntry(Command: c)).ToList())]);

    private static HookContext Context() => new(
        SessionId: "s",
        TranscriptPath: "/tmp/s.jsonl",
        Cwd: Path.GetTempPath(),
        ToolName: "Bash",
        ToolInput: new Dictionary<string, object?> { ["command"] = JsonSerializer.SerializeToElement("./deploy.sh --prod", TestJson.Options) });

    private static (HookRunner Runner, RecordingDecisionEngine Client, CapturingJevDiagnostics Diagnostics) Create(
        HookSettings settings, Func<string, string> stdout, RecordingDecisionEngine? client = null)
    {
        client ??= RecordingDecisionEngine.Answering(AskBrakeTests.Result(0.9));
        var diagnostics = new CapturingJevDiagnostics();
        var brake = new AskBrake(new DecisionRunner(client, new JevSettings(ApiKey: "", Enabled: true), diagnostics.LoggerFor<DecisionRunner>(), TimeProvider.System));
        return (new HookRunner(settings, new Executor(stdout), NullLogger<HookRunner>.Instance, askBrake: brake), client, diagnostics);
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
        Assert.Equal(AskBrakePoint.DenyReason("dataLoss", "Confirm deploy"), result.Reason);
        Assert.Single(result.Results);

        var (state, questions) = Assert.Single(client.Requests);
        Assert.Equal(["dataLoss", "secrets", "outsideProject", "hardToUndo"], questions.Select(q => q.Id));
        using var doc = JsonDocument.Parse(state);
        Assert.Equal("Bash", doc.RootElement.GetProperty("tool").GetString());
        Assert.Equal("Confirm deploy", doc.RootElement.GetProperty("hookReason").GetString());
        Assert.Equal("./deploy.sh --prod", doc.RootElement.GetProperty("input").GetProperty("command").GetString());
        Assert.Equal("hook.askBrake", diagnostics.Single().Point);
    }

    /// <summary>
    /// Jev is asked only about a PreToolUse ask that resolved to allow: a raw deny (even beside an ask, with a client
    /// that would answer "safe"), an allow, no decision, a PostToolUse ask and an ask under <c>askDefault: deny</c> never
    /// reach it and keep their own outcome.
    /// </summary>
    [Theory]
    [InlineData("raw-deny", true, "Never deploy")]
    [InlineData("allow", false, null)]
    [InlineData("no-decision", false, null)]
    [InlineData("post-tool-use-ask", false, null)]
    [InlineData("ask-default-deny", true, "Confirm deploy")]
    public async Task RawDeny_NeverConsultsJev_AndKeepsTheHookDenyReason(string scenario, bool blocked, string? reason)
    {
        var settings = scenario switch
        {
            "raw-deny" => Pre(null, "deny", "ask"),
            "post-tool-use-ask" => new HookSettings(PostToolUse: [new(Matcher: "Bash", Hooks: [new(Command: "post")])]),
            "ask-default-deny" => Pre("deny", "ask"),
            _ => Pre(null, "hook")
        };
        Func<string, string> stdout = scenario switch
        {
            "raw-deny" => command => command == "deny" ? Decision("deny", "Never deploy") : AskOutput,
            "allow" => _ => "{\"hookSpecificOutput\":{\"permissionDecision\":\"allow\"}}",
            "no-decision" => _ => "{}",
            _ => _ => AskOutput
        };
        var (runner, client, diagnostics) = Create(settings, stdout, RecordingDecisionEngine.Answering(AskBrakeTests.Result(0.01)));
        string eventName = scenario == "post-tool-use-ask" ? "PostToolUse" : "PreToolUse";

        var result = await runner.RunHooksAsync(eventName, Context());

        Assert.Equal(blocked, result.IsBlocked);
        Assert.Equal(reason, result.Reason);
        Assert.Empty(client.Requests);
        Assert.Empty(diagnostics.Events);
        // The same hooks without a brake give the same merge.
        var unbraked = await new HookRunner(settings, new Executor(stdout), NullLogger<HookRunner>.Instance).RunHooksAsync(eventName, Context());
        Assert.Equal((unbraked.RawDecision, unbraked.EffectiveDecision, unbraked.Reason),
            (result.RawDecision, result.EffectiveDecision, result.Reason));
    }

    /// <summary>A low-confidence or confident-safe answer, or a failing client, leaves the ask resolved to allow.</summary>
    [Theory]
    [InlineData(0.6)] // low confidence
    [InlineData(0.1)] // confident safe
    [InlineData(null)] // the client throws
    public async Task NotConfidentlyRisky_LeavesAllow(double? risky)
    {
        var client = risky is { } answer
            ? RecordingDecisionEngine.Answering(AskBrakeTests.Result(answer))
            : RecordingDecisionEngine.Throwing(new DecisionEngineException("overloaded", 529));
        var (runner, _, diagnostics) = Create(Pre(null, "ask"), _ => AskOutput, client);

        var result = await runner.RunHooksAsync("PreToolUse", Context());

        Assert.False(result.IsBlocked);
        Assert.Equal(HookDecision.Allow, result.EffectiveDecision);
        Assert.Null(result.Reason);
        Assert.Single(client.Requests);
        if (risky is null) Assert.Equal(DecisionFallbackReasons.HttpError, diagnostics.Single().FallbackReason);
    }
}
