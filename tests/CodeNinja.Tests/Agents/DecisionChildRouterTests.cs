using System.Text;
using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Exceptions;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Agents;

/// <summary>
/// The <c>subagent.route</c> decision through <see cref="DecisionChildRouter.RouteAsync"/>: confident answers, the effort
/// kept only when its own score is confident, fallbacks, the candidate profiles offered, the wire text and the cases that
/// ask nothing.
/// </summary>
public sealed class DecisionChildRouterTests
{
    private static readonly ChildRouteRequest Request = new("  fix   the\ttypo\n in README ", "docs", "parent");

    private static Settings TestSettings(Dictionary<string, Profile>? profiles = null) => new(
        Profiles: profiles ?? new(StringComparer.OrdinalIgnoreCase)
        {
            ["parent"] = new(ModelId: "big-model", Provider: new("https://example.com/v1", "key"), ReasoningEffort: "high"),
            ["cheap"] = new(ModelId: "small-model", Provider: new("https://example.com/v1", "key"), ReasoningEffort: "medium"),
            ["plain"] = new(ModelId: "plain-model", Provider: new("https://example.com/v1", "key"))
        });

    private static DecisionResult Result(string? choice, double? choiceConfidence, double? score, double? scoreConfidence,
        bool includeProfile = true, bool includeEffort = true)
    {
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
        if (includeProfile) answers["profile"] = new DecisionAnswer("choice", Choice: choice, Confidence: choiceConfidence);
        if (includeEffort) answers["effort"] = new DecisionAnswer("score", Score: score, Confidence: scoreConfidence);
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers,
            new JsonSerializerOptions(TestJson.Options) { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals }));
        return new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }

    private static (DecisionChildRouter Router, RecordingDecisionEngine Client, CapturingJevDiagnostics Diagnostics) Create(
        RecordingDecisionEngine client, JevSettings? jev = null, Settings? settings = null)
    {
        var diagnostics = new CapturingJevDiagnostics();
        // Opted in (jev.enabled: true) so the router asks the injected client.
        var optedIn = (jev ?? new JevSettings()) with { Enabled = true };
        return (new DecisionChildRouter(new DecisionRunner(client, optedIn, diagnostics.LoggerFor<DecisionRunner>(), TimeProvider.System), settings ?? TestSettings()),
            client, diagnostics);
    }

    [Theory]
    [InlineData("cheap", 0.14, "low")]
    [InlineData("cheap", 0.49, "low")]
    [InlineData("cheap", 0.5, "medium")]
    [InlineData("cheap", 1.49, "medium")]
    [InlineData("cheap", 1.5, "high")]
    [InlineData("cheap", 7, "high")]
    [InlineData("cheap", -1, "low")]
    [InlineData("cheap", double.PositiveInfinity, "high")]
    [InlineData("cheap", double.NegativeInfinity, "low")]
    [InlineData("plain", 2.0, null)] // a profile without a default effort gets no effort opinion
    public async Task Confident_ReturnsRoutedProfileAndEffort_AndLogsOpinion(string profile, double score, string? effort)
    {
        var (router, client, diagnostics) = Create(RecordingDecisionEngine.Answering(Result(profile, 0.9, score, 0.8)));

        var opinion = await router.RouteAsync(Request, CancellationToken.None);

        Assert.Equal(new ChildRouteOpinion(profile, effort), opinion);
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.Equal("subagent.route", log.Point);
        Assert.False(log.FallbackUsed);
        // The decision's confidence is the profile pick's.
        Assert.Equal(0.9, log.Confidence);
        Assert.Equal("jev-1.13.0", log.Model);
        Assert.Equal(opinion, log.Chosen);
    }

    /// <summary>
    /// The profile's confidence decides (the I/O matrix's "route effort unsure" row is the first case): an unsure effort
    /// score keeps the confident profile pick and drops only the effort, and an unsure profile pick falls back whatever the
    /// effort; both compare against the point's threshold, 0.7 unless configured.
    /// </summary>
    [Theory]
    [InlineData(0.95, 0.5, null, "cheap", null)]
    [InlineData(0.95, 0.7, null, "cheap", "medium")]
    [InlineData(0.3, 0.95, null, null, null)]
    [InlineData(0.95, 0.5, 0.4, "cheap", "medium")]
    [InlineData(0.6, 0.59, 0.6, "cheap", null)]
    public async Task TheProfilesConfidence_Decides_AndAnUnsureEffortIsDropped(
        double profileConfidence, double effortConfidence, double? threshold, string? profile, string? effort)
    {
        var jev = threshold is { } t ? new JevSettings(Subagent: new JevSubagentSettings(new JevDecisionPointSettings(Threshold: t))) : null;
        var (router, _, diagnostics) = Create(RecordingDecisionEngine.Answering(Result("cheap", profileConfidence, 1.0, effortConfidence)), jev);

        var opinion = await router.RouteAsync(Request, CancellationToken.None);

        Assert.Equal(new ChildRouteOpinion(profile, effort), opinion);
        var log = diagnostics.Single();
        Assert.Equal(profile is null, log.FallbackUsed);
        Assert.Equal(profile is null ? DecisionFallbackReasons.LowConfidence : null, log.FallbackReason);
        Assert.Equal(profileConfidence, log.Confidence);
        Assert.Equal(opinion, log.Chosen);
    }

    /// <summary>An effort answer that is missing or unusable leaves the effort to the profile, and the profile pick stands.</summary>
    [Theory]
    [InlineData("missing-effort")]
    [InlineData("no-score-confidence")]
    [InlineData("nan-score")]
    [InlineData("no-score")]
    public async Task UnusableEffort_RoutesTheProfileAlone(string failure)
    {
        var result = failure switch
        {
            "missing-effort" => Result("cheap", 0.9, 1, 0.9, includeEffort: false),
            "no-score-confidence" => Result("cheap", 0.9, 1, null),
            "nan-score" => Result("cheap", 0.9, double.NaN, 0.9),
            _ => Result("cheap", 0.9, null, 0.9)
        };
        var (router, _, diagnostics) = Create(RecordingDecisionEngine.Answering(result));

        Assert.Equal(new ChildRouteOpinion("cheap"), await router.RouteAsync(Request, CancellationToken.None));
        var log = diagnostics.Single();
        Assert.False(log.FallbackUsed);
        Assert.Equal(0.9, log.Confidence);
    }

    /// <summary>
    /// The wire text: fields named in backticks, the profile pick matched to how demanding the task is, and the effort levels
    /// as three task descriptions, lowest first.
    /// </summary>
    [Fact]
    public async Task Request_DescribesEachEffortLevel_AsASituation_AndNamesFieldsInBackticks()
    {
        var (router, client, _) = Create(RecordingDecisionEngine.Answering(Result("cheap", 0.9, 0, 0.9)));

        await router.RouteAsync(Request, CancellationToken.None);

        var (_, questions) = Assert.Single(client.Requests);
        var effort = Assert.IsType<ScoreQuestion>(questions.Single(q => q.Id == "effort"));
        Assert.Equal(
        [
            "A quick, mechanical task with a clear answer: look something up, read or summarize a few files, or make a small, " +
            "well-specified edit.",
            "A typical task: a contained change, a focused investigation, or a fix whose cause is known, touching a few files.",
            "A hard or open-ended task: design work, debugging an unknown cause, a change across many files, or careful " +
            "reasoning about correctness."
        ], effort.Levels);
        Assert.EndsWith(" How much reasoning effort does `task` need?", effort.Instructions, StringComparison.Ordinal);
        Assert.EndsWith(" Pick the model profile that matches how demanding `task` is: a small, fast profile for quick mechanical " +
                        "work, a mid-sized one for typical changes, and the strongest one for hard or open-ended work.",
            questions.Single(q => q.Id == "profile").Instructions, StringComparison.Ordinal);
        Assert.All(questions, q => Assert.Contains("`task` is the delegated prompt, `agentType` the sub-agent's type (or null) and " +
                                                   "`parentProfile`", q.Instructions));
    }

    [Theory]
    [InlineData("http")]
    [InlineData("missing-profile")]
    [InlineData("no-choice-confidence")]
    [InlineData("nan-choice-confidence")]
    [InlineData("unknown-choice")]
    public async Task EngineFailure_ReturnsEmptyOpinion(string failure)
    {
        RecordingDecisionEngine client = failure switch
        {
            "http" => RecordingDecisionEngine.Throwing(new DecisionEngineException("HTTP 529", 529)),
            "missing-profile" => RecordingDecisionEngine.Answering(Result("cheap", 0.9, 1, 0.9, includeProfile: false)),
            "no-choice-confidence" => RecordingDecisionEngine.Answering(Result("cheap", null, 1, 0.9)),
            "nan-choice-confidence" => RecordingDecisionEngine.Answering(Result("cheap", double.NaN, 1, 0.9)),
            _ => RecordingDecisionEngine.Answering(Result("CHEAP", 0.9, 1, 0.9)),
        };
        var (router, _, diagnostics) = Create(client);

        Assert.Equal(new ChildRouteOpinion(), await router.RouteAsync(Request, CancellationToken.None));
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.True(log.FallbackUsed);
        Assert.Equal(failure == "http" ? DecisionFallbackReasons.HttpError : DecisionFallbackReasons.NoInterpretation, log.FallbackReason);
    }

    [Fact]
    public async Task Candidates_SkipAliasesUnresolvableAndUnusableProfiles_AndCapAtMaxChoiceOptions()
    {
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        var a = new Profile(ModelId: "model-a", Provider: new("https://example.com/v1", "key"), ReasoningEffort: "medium");
        var profiles = new Dictionary<string, Profile>(StringComparer.Ordinal)
        {
            ["a"] = a,
            ["a2"] = a,
            ["x"] = new(ModelId: "same"),
            ["y"] = new(ModelId: "same"),
            ["b"] = new(ModelId: "model-b", Provider: new("https://example.com/v1", "${" + unset + "}")),
            ["sub"] = new(ModelId: "gpt", Provider: new(Auth: ProviderSettings.ChatGptAuth), Protocol: "responses", ReasoningEffort: "low")
        };
        for (int i = 0; i < 300; i++) profiles["p" + i] = new(ModelId: "m" + i);
        var asked = new List<string?>();
        var client = RecordingDecisionEngine.Answering(Result("sub", 0.9, 0, 0.9));
        var router = new DecisionChildRouter(new DecisionRunner(client, new JevSettings(Enabled: true), new CapturingJevDiagnostics().LoggerFor<DecisionRunner>(), TimeProvider.System),
            new Settings(Profiles: profiles), p =>
            {
                asked.Add(p.ModelId);
                return p.Provider?.Auth is null;
            });

        var opinion = await router.RouteAsync(Request, CancellationToken.None);

        var choice = Assert.IsType<ChoiceQuestion>(Assert.Single(client.Requests).Questions.Single(q => q.Id == "profile"));
        Assert.Equal(DecisionLimits.MaxChoiceOptions, choice.Options.Count);
        Assert.Equal(["a", "x", "p0"], choice.Options.Keys.Take(3));
        Assert.DoesNotContain("sub", choice.Options.Keys);
        // The usability check is asked only for profiles that resolve.
        Assert.Contains("gpt", asked);
        Assert.DoesNotContain("model-b", asked);
        // An answer naming a profile that is no candidate is no opinion.
        Assert.Equal(new ChildRouteOpinion(), opinion);
    }

    [Theory]
    [InlineData("no-profiles", 0)]
    [InlineData("empty", 0)]
    [InlineData("unresolvable", 0)]
    [InlineData("single-without-effort", 0)]
    [InlineData("single-blank-effort", 0)]
    [InlineData("single-with-effort", 1)]
    public async Task NoChoiceToMake_ReturnsEmptyOpinion_WithoutRequestOrEvent(string profiles, int requests)
    {
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        Profile Solo(string? effort) => new(ModelId: "solo-model", Provider: new("https://example.com/v1", "key"), ReasoningEffort: effort);
        var settings = profiles switch
        {
            "no-profiles" => new Settings(),
            "empty" => new Settings(Profiles: new()),
            "unresolvable" => new Settings(Profiles: new() { ["b"] = new(ModelId: "m", ApiKey: "${" + unset + "}") }),
            "single-without-effort" => TestSettings(new() { ["solo"] = Solo(null) }),
            "single-blank-effort" => TestSettings(new() { ["solo"] = Solo("  ") }),
            _ => TestSettings(new() { ["solo"] = Solo("medium") })
        };
        var (router, client, diagnostics) = Create(RecordingDecisionEngine.Answering(Result("solo", 0.9, 1.0, 0.9)), settings: settings);

        var opinion = await router.RouteAsync(Request, CancellationToken.None);

        Assert.Equal(requests == 0 ? new ChildRouteOpinion() : new ChildRouteOpinion("solo", "medium"), opinion);
        Assert.Equal(requests, client.Requests.Count);
        Assert.Equal(requests, diagnostics.Events.Count);
    }

    [Fact]
    public async Task HugePrompt_IsCutToFitOneRequest_AndStaysJson()
    {
        // Mixed ASCII, quotes (escaped in JSON) and astral runes, so the cut must be rune- and escape-aware.
        string prompt = string.Concat(Enumerable.Repeat("word \"q\" \U0001F600 ", 200_000 / 16));
        var (router, client, _) = Create(RecordingDecisionEngine.Answering(Result("cheap", 0.9, 0, 0.9)));

        await router.RouteAsync(new ChildRouteRequest(prompt, null, "parent"), CancellationToken.None);

        var (state, questions) = Assert.Single(client.Requests);
        Assert.True(Encoding.UTF8.GetByteCount(state) + questions.Max(DecisionLimits.QuestionBytes) <= DecisionLimits.MaxStateAndQuestionBytes);
        // DecisionLimits' generic cut would leave the state invalid JSON; the router cuts the task itself.
        using var doc = JsonDocument.Parse(state);
        string task = doc.RootElement.GetProperty("task").GetString()!;
        Assert.EndsWith("…", task);
        Assert.True(task.Length > 10_000);
        Assert.False(char.IsHighSurrogate(task[^2]));
    }
}
