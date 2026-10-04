using System.Text;
using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Jev;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Agents;

public sealed class JevChildRouterTests
{
    private static readonly ChildRouteRequest Request = new("  fix   the\ttypo\n in README ", "docs", "parent");

    private static Settings TestSettings(Dictionary<string, Profile>? profiles = null) => new(
        Profiles: profiles ?? new(StringComparer.OrdinalIgnoreCase)
        {
            ["parent"] = new(ModelId: "big-model", Provider: new("https://example.com/v1", "key"), ReasoningEffort: "high"),
            ["cheap"] = new(ModelId: "small-model", Provider: new("https://example.com/v1", "key"), ReasoningEffort: "medium"),
            ["plain"] = new(ModelId: "plain-model", Provider: new("https://example.com/v1", "key"))
        });

    private static JevResult Result(string? choice, double? choiceConfidence, double? score, double? scoreConfidence,
        bool includeProfile = true, bool includeEffort = true)
    {
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal);
        if (includeProfile) answers["profile"] = new JevAnswer("choice", Choice: choice, Confidence: choiceConfidence);
        if (includeEffort) answers["effort"] = new JevAnswer("score", Score: score, Confidence: scoreConfidence);
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers,
            new JsonSerializerOptions { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals }));
        return new JevResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }

    private static (JevChildRouter Router, RecordingJevClient Client, CapturingJevDiagnostics Diagnostics) Create(
        RecordingJevClient client, JevSettings? jev = null, Settings? settings = null)
    {
        var diagnostics = new CapturingJevDiagnostics();
        // Opted in (jev.enabled: true) so the router asks the injected client.
        var optedIn = (jev ?? new JevSettings()) with { Enabled = true };
        return (new JevChildRouter(new JevDecisions(client, optedIn, diagnostics), settings ?? TestSettings()),
            client, diagnostics);
    }

    [Fact]
    public async Task Confident_ReturnsRoutedProfileAndEffort_AndLogsOpinion()
    {
        var (router, client, diagnostics) = Create(RecordingJevClient.Answering(Result("cheap", 0.9, 0.14, 0.8)));

        var opinion = await router.RouteAsync(Request, CancellationToken.None);

        Assert.Equal(new ChildRouteOpinion("cheap", "low"), opinion);
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.Equal("subagent.route", log.Point);
        Assert.False(log.FallbackUsed);
        Assert.Equal(0.8, log.Confidence);
        Assert.Equal("jev-1.13.0", log.Model);
        Assert.Equal(new ChildRouteOpinion("cheap", "low"), log.Chosen);
        Assert.Equal("""{"model":"cheap","effort":"low"}""",
            JsonSerializer.Serialize(log.Chosen, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Theory]
    [InlineData(1.5, "high")]
    [InlineData(1.49, "medium")]
    [InlineData(2.0, "high")]
    [InlineData(7, "high")]
    [InlineData(-1, "low")]
    [InlineData(0.5, "medium")]
    [InlineData(0.49, "low")]
    [InlineData(double.PositiveInfinity, "high")]
    [InlineData(double.NegativeInfinity, "low")]
    public async Task Score_RoundsHalfUpAndClamps(double score, string effort)
    {
        Assert.Equal(effort, SubagentRoutePoint.EffortFor(score));
        var (router, _, _) = Create(RecordingJevClient.Answering(Result("cheap", 0.9, score, 0.9)));
        Assert.Equal(new ChildRouteOpinion("cheap", effort), await router.RouteAsync(Request, CancellationToken.None));
    }

    [Fact]
    public async Task LowConfidence_OnEitherAnswer_ReturnsEmptyOpinion()
    {
        var (router, _, diagnostics) = Create(RecordingJevClient.Answering(Result("cheap", 0.95, 1.0, 0.5)));

        Assert.Equal(new ChildRouteOpinion(), await router.RouteAsync(Request, CancellationToken.None));
        var log = diagnostics.Single();
        Assert.True(log.FallbackUsed);
        Assert.Equal(JevFallbackReasons.LowConfidence, log.FallbackReason);
        Assert.Equal(0.5, log.Confidence);
        Assert.Equal(new ChildRouteOpinion(), log.Chosen);
    }

    [Fact]
    public async Task LowProfileConfidence_BelowEffortConfidence_ReturnsEmptyOpinion()
    {
        var (router, _, diagnostics) = Create(RecordingJevClient.Answering(Result("cheap", 0.3, 1.0, 0.95)));

        Assert.Equal(new ChildRouteOpinion(), await router.RouteAsync(Request, CancellationToken.None));
        var log = diagnostics.Single();
        Assert.Equal(JevFallbackReasons.LowConfidence, log.FallbackReason);
        Assert.Equal(0.3, log.Confidence);
    }

    [Fact]
    public async Task ChosenProfileWithoutDefaultEffort_GetsNoEffortOpinion()
    {
        var (router, _, diagnostics) = Create(RecordingJevClient.Answering(Result("plain", 0.9, 2.0, 0.8)));

        Assert.Equal(new ChildRouteOpinion("plain", null), await router.RouteAsync(Request, CancellationToken.None));
        var log = diagnostics.Single();
        Assert.False(log.FallbackUsed);
        Assert.Equal(0.8, log.Confidence);
    }

    [Fact]
    public async Task ConfiguredThreshold_IsHonored()
    {
        var jev = new JevSettings(Subagent: new JevSubagentSettings(new JevDecisionPointSettings(Threshold: 0.4)));
        var (router, _, _) = Create(RecordingJevClient.Answering(Result("cheap", 0.95, 1.0, 0.5)), jev);

        Assert.Equal(new ChildRouteOpinion("cheap", "medium"), await router.RouteAsync(Request, CancellationToken.None));
    }

    [Fact]
    public async Task NoKey_ReturnsEmptyOpinion_WithOneNoKeyEvent()
    {
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        var diagnostics = new CapturingJevDiagnostics();
        var settings = TestSettings() with { Jev = new JevSettings(ApiKey: "${" + unset + "}", Enabled: true) };
        var router = new JevChildRouter(JevDecisions.Create(settings, diagnostics), settings);

        Assert.Equal(new ChildRouteOpinion(), await router.RouteAsync(Request, CancellationToken.None));
        var log = diagnostics.Single();
        Assert.Equal("subagent.route", log.Point);
        Assert.True(log.FallbackUsed);
        Assert.Equal(JevFallbackReasons.NoKey, log.FallbackReason);
    }

    public static TheoryData<string> Failures() =>
        ["timeout", "http", "missing-profile", "missing-effort", "no-choice-confidence", "no-score-confidence",
         "unknown-choice", "nan-score", "no-score"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task JevFailure_ReturnsEmptyOpinion(string failure)
    {
        RecordingJevClient client = failure switch
        {
            "timeout" => new RecordingJevClient(async (_, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("unreachable");
            }),
            "http" => RecordingJevClient.Throwing(new JevException("HTTP 529", 529)),
            "missing-profile" => RecordingJevClient.Answering(Result("cheap", 0.9, 1, 0.9, includeProfile: false)),
            "missing-effort" => RecordingJevClient.Answering(Result("cheap", 0.9, 1, 0.9, includeEffort: false)),
            "no-choice-confidence" => RecordingJevClient.Answering(Result("cheap", null, 1, 0.9)),
            "no-score-confidence" => RecordingJevClient.Answering(Result("cheap", 0.9, 1, null)),
            "unknown-choice" => RecordingJevClient.Answering(Result("CHEAP", 0.9, 1, 0.9)),
            "nan-score" => RecordingJevClient.Answering(Result("cheap", 0.9, double.NaN, 0.9)),
            _ => RecordingJevClient.Answering(Result("cheap", 0.9, null, 0.9)),
        };
        var (router, _, diagnostics) = Create(client, new JevSettings(Timeout: 1));

        Assert.Equal(new ChildRouteOpinion(), await router.RouteAsync(Request, CancellationToken.None));
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.True(log.FallbackUsed);
        Assert.Equal(failure switch
        {
            "timeout" => JevFallbackReasons.Timeout,
            "http" => JevFallbackReasons.HttpError,
            _ => JevFallbackReasons.NoInterpretation
        }, log.FallbackReason);
    }

    [Fact]
    public void Candidates_SkipAliasesAndUnresolvableProfiles()
    {
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        var a = new Profile(ModelId: "model-a", Provider: new("https://example.com/v1", "key"), ReasoningEffort: "medium");
        var profiles = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = a,
            ["A2"] = a,
            ["b"] = new(ModelId: "model-b", Provider: new("https://example.com/v1", "${" + unset + "}"))
        };

        Assert.Equal([new SubagentRouteCandidate("a", "model-a", "medium")],
            SubagentRoutePoint.Candidates(new Settings(Profiles: profiles)));
    }

    // Story 14.3: the REPL passes its ChatGPT sign-in check; a profile it rejects is left out like an unresolvable one.
    [Fact]
    public void Candidates_SkipProfilesTheUsabilityCheckRejects_AndAskItOnlyForResolvedProfiles()
    {
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        var profiles = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = new(ModelId: "model-a", Provider: new("https://example.com/v1", "key"), ReasoningEffort: "medium"),
            ["sub"] = new(ModelId: "gpt", Provider: new(Auth: ProviderSettings.ChatGptAuth), Protocol: "responses", ReasoningEffort: "low"),
            ["b"] = new(ModelId: "model-b", Provider: new("https://example.com/v1", "${" + unset + "}"))
        };
        var settings = new Settings(Profiles: profiles);
        var asked = new List<string?>();
        bool NeedsNoSignIn(Profile p)
        {
            asked.Add(p.ModelId);
            return p.Provider?.Auth is null;
        }

        Assert.Equal([new SubagentRouteCandidate("a", "model-a", "medium")], SubagentRoutePoint.Candidates(settings, NeedsNoSignIn));
        Assert.Equal(["model-a", "gpt"], asked);

        Assert.Equal(
            [new SubagentRouteCandidate("a", "model-a", "medium"), new SubagentRouteCandidate("sub", "gpt", "low")],
            SubagentRoutePoint.Candidates(settings, _ => true));
        Assert.Equal(SubagentRoutePoint.Candidates(settings, _ => true), SubagentRoutePoint.Candidates(settings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Router_OffersAProfileOnlyWhileTheUsabilityCheckAcceptsIt(bool usable)
    {
        var settings = TestSettings();
        var client = RecordingJevClient.Answering(Result("cheap", 0.9, 0, 0.9));
        var router = new JevChildRouter(new JevDecisions(client, new JevSettings(Enabled: true), new CapturingJevDiagnostics()),
            settings, p => usable || p.ModelId != "small-model");

        var opinion = await router.RouteAsync(Request, CancellationToken.None);

        var choice = Assert.IsType<ChoiceQuestion>(Assert.Single(client.Requests).Questions.Single(q => q.Id == "profile"));
        Assert.Equal(usable ? ["parent", "cheap", "plain"] : ["parent", "plain"], choice.Options.Keys);
        // An answer naming a profile that is no candidate is no opinion.
        Assert.Equal(usable ? new ChildRouteOpinion("cheap", "low") : new ChildRouteOpinion(), opinion);
    }

    // With Jev off (the default) or the point off, routing must not read credential files: the check is never called.
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, false)]
    public async Task Router_NeverCallsTheUsabilityCheck_WhileThePointIsDisabled(bool jevEnabled, bool? pointEnabled)
    {
        var client = RecordingJevClient.Answering(Result("cheap", 0.9, 0, 0.9));
        var diagnostics = new CapturingJevDiagnostics();
        var jev = new JevSettings(Enabled: jevEnabled,
            Subagent: pointEnabled is { } enabled ? new JevSubagentSettings(new JevDecisionPointSettings(Enabled: enabled)) : null);
        int calls = 0;
        var router = new JevChildRouter(new JevDecisions(client, jev, diagnostics), TestSettings(), _ =>
        {
            Interlocked.Increment(ref calls);
            return false;
        });

        Assert.Equal(new ChildRouteOpinion(), await router.RouteAsync(Request, CancellationToken.None));

        Assert.Equal(0, calls);
        Assert.Empty(client.Requests);
        // The disabled fallback and its one log line are as without a check.
        var log = diagnostics.Single();
        Assert.True(log.FallbackUsed);
        Assert.Equal(JevFallbackReasons.Disabled, log.FallbackReason);
    }

    [Fact]
    public void Candidates_SkipValueEqualAliases_AndCapAtMaxChoiceOptions()
    {
        var profiles = new Dictionary<string, Profile>(StringComparer.Ordinal)
        {
            ["x"] = new(ModelId: "same"),
            ["y"] = new(ModelId: "same")
        };
        for (int i = 0; i < 300; i++) profiles["p" + i] = new(ModelId: "m" + i);

        var candidates = SubagentRoutePoint.Candidates(new Settings(Profiles: profiles));

        Assert.Equal(JevLimits.MaxChoiceOptions, candidates.Count);
        Assert.Equal("x", candidates[0].Name);
        Assert.Equal("p0", candidates[1].Name);
    }

    [Fact]
    public async Task Request_HasProfileChoiceEffortScoreAndStateJson()
    {
        var (router, client, _) = Create(RecordingJevClient.Answering(Result("cheap", 0.9, 0, 0.9)));

        await router.RouteAsync(Request, CancellationToken.None);

        var (state, questions) = Assert.Single(client.Requests);
        Assert.Equal(2, questions.Count);
        var profile = Assert.IsType<ChoiceQuestion>(questions[0]);
        Assert.Equal("profile", profile.Id);
        Assert.Equal("choice", profile.Type);
        Assert.Equal(["parent", "cheap", "plain"], profile.Options.Keys);
        Assert.Equal("model big-model, default reasoning effort high", profile.Options["parent"]);
        Assert.Equal("model small-model, default reasoning effort medium", profile.Options["cheap"]);
        Assert.Equal("model plain-model, default reasoning effort none", profile.Options["plain"]);
        var effort = Assert.IsType<ScoreQuestion>(questions[1]);
        Assert.Equal("effort", effort.Id);
        Assert.Equal("score", effort.Type);
        Assert.Equal(["low", "medium", "high"], effort.Levels);

        using var doc = JsonDocument.Parse(state);
        Assert.Equal(["task", "agentType", "parentProfile"], doc.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("fix the typo in README", doc.RootElement.GetProperty("task").GetString());
        Assert.Equal("docs", doc.RootElement.GetProperty("agentType").GetString());
        Assert.Equal("parent", doc.RootElement.GetProperty("parentProfile").GetString());
    }

    [Fact]
    public async Task Request_WithoutAgentType_HasNullAgentType()
    {
        var (router, client, _) = Create(RecordingJevClient.Answering(Result("cheap", 0.9, 0, 0.9)));

        await router.RouteAsync(new ChildRouteRequest("task", null, "cheap"), CancellationToken.None);

        using var doc = JsonDocument.Parse(Assert.Single(client.Requests).State);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("agentType").ValueKind);
        Assert.Equal("cheap", doc.RootElement.GetProperty("parentProfile").GetString());
    }

    [Fact]
    public void Request_IsDeterministic()
    {
        var point = new SubagentRoutePoint();
        var input = new SubagentRouteInput(Request, SubagentRoutePoint.Candidates(TestSettings()));

        var first = point.BuildRequest(input);
        var second = point.BuildRequest(input);

        Assert.Equal(first.State, second.State);
        Assert.Equal(first.Questions.Select(JevLimits.QuestionBytes), second.Questions.Select(JevLimits.QuestionBytes));
        Assert.Equal(first, JevLimits.Enforce(first));
    }

    [Fact]
    public async Task HugePrompt_IsCutToFitOneRequest_AndStaysJson()
    {
        // Mixed ASCII, quotes (escaped in JSON) and astral runes, so the cut must be rune- and escape-aware.
        string prompt = string.Concat(Enumerable.Repeat("word \"q\" \U0001F600 ", 200_000 / 16));
        var (router, client, _) = Create(RecordingJevClient.Answering(Result("cheap", 0.9, 0, 0.9)));

        await router.RouteAsync(new ChildRouteRequest(prompt, null, "parent"), CancellationToken.None);

        var (state, questions) = Assert.Single(client.Requests);
        Assert.True(Encoding.UTF8.GetByteCount(state) + questions.Max(JevLimits.QuestionBytes) <= JevLimits.MaxStateAndQuestionBytes);
        Assert.DoesNotContain(JevLimits.TruncationMarker, state);
        using var doc = JsonDocument.Parse(state);
        string task = doc.RootElement.GetProperty("task").GetString()!;
        Assert.EndsWith("…", task);
        Assert.True(task.Length > 10_000);
        Assert.False(char.IsHighSurrogate(task[^2]));
    }

    [Fact]
    public async Task NoCandidates_ReturnsEmptyOpinion_WithoutRequestOrEvent()
    {
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        Settings[] settings =
        [
            new Settings(),
            new Settings(Profiles: new()),
            new Settings(Profiles: new() { ["b"] = new(ModelId: "m", ApiKey: "${" + unset + "}") })
        ];
        foreach (var s in settings)
        {
            var (router, client, diagnostics) = Create(RecordingJevClient.Throwing(new InvalidOperationException("never")), settings: s);

            Assert.Equal(new ChildRouteOpinion(), await router.RouteAsync(Request, CancellationToken.None));
            Assert.Empty(client.Requests);
            Assert.Empty(diagnostics.Events);
        }
    }

    [Fact]
    public async Task SingleCandidateWithoutEffort_ReturnsEmptyOpinion_WithoutRequestOrEvent()
    {
        var settings = TestSettings(new(StringComparer.OrdinalIgnoreCase)
        {
            ["solo"] = new(ModelId: "solo-model", Provider: new("https://example.com/v1", "key"))
        });
        var (router, client, diagnostics) = Create(RecordingJevClient.Throwing(new InvalidOperationException("never")), settings: settings);

        Assert.Equal(new ChildRouteOpinion(), await router.RouteAsync(Request, CancellationToken.None));
        Assert.Empty(client.Requests);
        Assert.Empty(diagnostics.Events);
    }

    [Fact]
    public async Task SingleCandidateWithBlankEffort_ReturnsEmptyOpinion_WithoutRequestOrEvent()
    {
        var settings = TestSettings(new(StringComparer.OrdinalIgnoreCase)
        {
            ["solo"] = new(ModelId: "solo-model", Provider: new("https://example.com/v1", "key"), ReasoningEffort: "  ")
        });
        var (router, client, diagnostics) = Create(RecordingJevClient.Throwing(new InvalidOperationException("never")), settings: settings);

        Assert.Equal(new ChildRouteOpinion(), await router.RouteAsync(Request, CancellationToken.None));
        Assert.Empty(client.Requests);
        Assert.Empty(diagnostics.Events);
    }

    [Fact]
    public async Task SingleCandidateWithoutEffort_AlreadyCancelled_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var settings = TestSettings(new(StringComparer.OrdinalIgnoreCase)
        {
            ["solo"] = new(ModelId: "solo-model", Provider: new("https://example.com/v1", "key"))
        });
        var (router, client, _) = Create(RecordingJevClient.Throwing(new InvalidOperationException("never")), settings: settings);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => router.RouteAsync(Request, cts.Token).AsTask());
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task SingleCandidateWithEffort_StillAsksJevOnce()
    {
        var settings = TestSettings(new(StringComparer.OrdinalIgnoreCase)
        {
            ["solo"] = new(ModelId: "solo-model", Provider: new("https://example.com/v1", "key"), ReasoningEffort: "medium")
        });
        var (router, client, diagnostics) = Create(RecordingJevClient.Answering(Result("solo", 0.9, 1.0, 0.9)), settings: settings);

        Assert.Equal(new ChildRouteOpinion("solo", "medium"), await router.RouteAsync(Request, CancellationToken.None));
        Assert.Single(client.Requests);
        Assert.False(diagnostics.Single().FallbackUsed);
    }

    [Fact]
    public async Task RouteDisabled_ReturnsEmptyOpinion_WithoutRequest_AndOneDisabledEvent()
    {
        var jev = new JevSettings(Subagent: new JevSubagentSettings(new JevDecisionPointSettings(Enabled: false)));
        var (router, client, diagnostics) = Create(RecordingJevClient.Throwing(new InvalidOperationException("never")), jev);

        Assert.Equal(new ChildRouteOpinion(), await router.RouteAsync(Request, CancellationToken.None));
        Assert.Empty(client.Requests);
        var log = diagnostics.Single();
        Assert.Equal("subagent.route", log.Point);
        Assert.True(log.FallbackUsed);
        Assert.Equal(JevFallbackReasons.Disabled, log.FallbackReason);
        Assert.Null(log.Model);
    }

    [Fact]
    public async Task OtherPointDisabled_RouteStillAsksJev()
    {
        var jev = new JevSettings(Skill: new JevSkillSettings(new JevDecisionPointSettings(Enabled: false)));
        var (router, client, _) = Create(RecordingJevClient.Answering(Result("cheap", 0.9, 0.14, 0.8)), jev);

        Assert.Equal(new ChildRouteOpinion("cheap", "low"), await router.RouteAsync(Request, CancellationToken.None));
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var client = new RecordingJevClient(async (_, _, token) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        });
        var (router, _, _) = Create(client);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => router.RouteAsync(Request, cts.Token).AsTask());
    }

    [Fact]
    public async Task AlreadyCancelled_Propagates_EvenWithNoCandidates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var (router, _, _) = Create(RecordingJevClient.Throwing(new InvalidOperationException("never")), settings: new Settings());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => router.RouteAsync(Request, cts.Token).AsTask());
    }
}
