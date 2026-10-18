using System.Text;
using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Jev;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Agents;

/// <summary>
/// The <c>subagent.route</c> Jev decision through <see cref="JevChildRouter.RouteAsync"/>: confident answers, fallbacks,
/// the candidate profiles offered and the cases that ask nothing.
/// </summary>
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
            new JsonSerializerOptions(TestJson.Options) { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals }));
        return new JevResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }

    private static (JevChildRouter Router, RecordingJevClient Client, CapturingJevDiagnostics Diagnostics) Create(
        RecordingJevClient client, JevSettings? jev = null, Settings? settings = null)
    {
        var diagnostics = new CapturingJevDiagnostics();
        // Opted in (jev.enabled: true) so the router asks the injected client.
        var optedIn = (jev ?? new JevSettings()) with { Enabled = true };
        return (new JevChildRouter(new JevDecisions(client, optedIn, diagnostics.LoggerFor<JevDecisions>()), settings ?? TestSettings()),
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
        var (router, client, diagnostics) = Create(RecordingJevClient.Answering(Result(profile, 0.9, score, 0.8)));

        var opinion = await router.RouteAsync(Request, CancellationToken.None);

        Assert.Equal(new ChildRouteOpinion(profile, effort), opinion);
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.Equal("subagent.route", log.Point);
        Assert.False(log.FallbackUsed);
        Assert.Equal(0.8, log.Confidence);
        Assert.Equal("jev-1.13.0", log.Model);
        Assert.Equal(opinion, log.Chosen);
    }

    [Theory]
    [InlineData(0.95, 0.5, null, false)]
    [InlineData(0.3, 0.95, null, false)]
    [InlineData(0.95, 0.5, 0.4, true)]
    public async Task LowConfidence_OnEitherAnswer_ReturnsEmptyOpinion_UnlessUnderTheConfiguredThreshold(
        double profileConfidence, double effortConfidence, double? threshold, bool routed)
    {
        var jev = threshold is { } t ? new JevSettings(Subagent: new JevSubagentSettings(new JevDecisionPointSettings(Threshold: t))) : null;
        var (router, _, diagnostics) = Create(RecordingJevClient.Answering(Result("cheap", profileConfidence, 1.0, effortConfidence)), jev);

        var opinion = await router.RouteAsync(Request, CancellationToken.None);

        Assert.Equal(routed ? new ChildRouteOpinion("cheap", "medium") : new ChildRouteOpinion(), opinion);
        var log = diagnostics.Single();
        Assert.Equal(!routed, log.FallbackUsed);
        Assert.Equal(routed ? null : JevFallbackReasons.LowConfidence, log.FallbackReason);
        Assert.Equal(Math.Min(profileConfidence, effortConfidence), log.Confidence);
        Assert.Equal(opinion, log.Chosen);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("missing-profile")]
    [InlineData("missing-effort")]
    [InlineData("no-choice-confidence")]
    [InlineData("no-score-confidence")]
    [InlineData("unknown-choice")]
    [InlineData("nan-score")]
    [InlineData("no-score")]
    public async Task JevFailure_ReturnsEmptyOpinion(string failure)
    {
        RecordingJevClient client = failure switch
        {
            "http" => RecordingJevClient.Throwing(new JevException("HTTP 529", 529)),
            "missing-profile" => RecordingJevClient.Answering(Result("cheap", 0.9, 1, 0.9, includeProfile: false)),
            "missing-effort" => RecordingJevClient.Answering(Result("cheap", 0.9, 1, 0.9, includeEffort: false)),
            "no-choice-confidence" => RecordingJevClient.Answering(Result("cheap", null, 1, 0.9)),
            "no-score-confidence" => RecordingJevClient.Answering(Result("cheap", 0.9, 1, null)),
            "unknown-choice" => RecordingJevClient.Answering(Result("CHEAP", 0.9, 1, 0.9)),
            "nan-score" => RecordingJevClient.Answering(Result("cheap", 0.9, double.NaN, 0.9)),
            _ => RecordingJevClient.Answering(Result("cheap", 0.9, null, 0.9)),
        };
        var (router, _, diagnostics) = Create(client);

        Assert.Equal(new ChildRouteOpinion(), await router.RouteAsync(Request, CancellationToken.None));
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.True(log.FallbackUsed);
        Assert.Equal(failure == "http" ? JevFallbackReasons.HttpError : JevFallbackReasons.NoInterpretation, log.FallbackReason);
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
        var client = RecordingJevClient.Answering(Result("sub", 0.9, 0, 0.9));
        var router = new JevChildRouter(new JevDecisions(client, new JevSettings(Enabled: true), new CapturingJevDiagnostics().LoggerFor<JevDecisions>()),
            new Settings(Profiles: profiles), p =>
            {
                asked.Add(p.ModelId);
                return p.Provider?.Auth is null;
            });

        var opinion = await router.RouteAsync(Request, CancellationToken.None);

        var choice = Assert.IsType<ChoiceQuestion>(Assert.Single(client.Requests).Questions.Single(q => q.Id == "profile"));
        Assert.Equal(JevLimits.MaxChoiceOptions, choice.Options.Count);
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
        var (router, client, diagnostics) = Create(RecordingJevClient.Answering(Result("solo", 0.9, 1.0, 0.9)), settings: settings);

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
        var (router, client, _) = Create(RecordingJevClient.Answering(Result("cheap", 0.9, 0, 0.9)));

        await router.RouteAsync(new ChildRouteRequest(prompt, null, "parent"), CancellationToken.None);

        var (state, questions) = Assert.Single(client.Requests);
        Assert.True(Encoding.UTF8.GetByteCount(state) + questions.Max(JevLimits.QuestionBytes) <= JevLimits.MaxStateAndQuestionBytes);
        // JevLimits' generic cut would leave the state invalid JSON; the router cuts the task itself.
        using var doc = JsonDocument.Parse(state);
        string task = doc.RootElement.GetProperty("task").GetString()!;
        Assert.EndsWith("…", task);
        Assert.True(task.Length > 10_000);
        Assert.False(char.IsHighSurrogate(task[^2]));
    }
}
