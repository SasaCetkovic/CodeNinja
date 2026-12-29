using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Jev;
using CodeNinja.Session;
using CodeNinja.Tests.Jev;
using CodeNinja.Tests.Providers.ChatGpt;

namespace CodeNinja.Tests.Decisions;

/// <summary>
/// <see cref="DecisionRunner.RunAsync"/> over a throwaway decision point and the Jev engine: confident answers, thresholds,
/// the opt-in and per-point gates, fail-open fallbacks, the backoff after a 401, 403, 429 or 529, and cancellation, each
/// logged once.
/// </summary>
public class DecisionRunnerTests
{
    private const string Key = "sk-jev-secret-key-value";

    private sealed class CapturingDiagnostics : IDiagnosticsSink
    {
        public List<(string Kind, object Fields)> Events { get; } = [];

        public void Write(string kind, JsonObject fields) => Record(kind, fields);

        public void Write(string kind, IDiagnosticFields fields) => Record(kind, fields);

        private void Record(string kind, object fields)
        {
            lock (Events)
            {
                Events.Add((kind, fields));
            }
        }

        public DecisionLogEntry Single()
        {
            var (kind, fields) = Assert.Single(Events);
            Assert.Equal("jev", kind);
            return Assert.IsType<DecisionLogEntry>(fields);
        }
    }

    /// <summary>
    /// Throwaway point: asks a choice between "edit" and "read" over a filtered input and returns the choice.
    /// </summary>
    private sealed class TestPoint : DecisionPoint<string, string>
    {
        public TestPoint(DecisionPointId point = DecisionPointId.SubagentRoute) : base(point)
        {
        }

        public Func<string, DecisionRequest>? BuildOverride { get; init; }
        public bool ThrowInInterpret { get; init; }
        public bool InterpretNull { get; init; }
        public bool ThrowInFormatChosen { get; init; }

        public override JsonElement? FormatChosen(string value) =>
            ThrowInFormatChosen
                ? throw new InvalidOperationException("formatter bug")
                : CodeNinja.Utilities.JsonValues.FromString(value);

        public override DecisionRequest BuildRequest(string input) =>
            BuildOverride?.Invoke(input) ?? new DecisionRequest(
                "Task: " + input.Trim(),
                [new ChoiceQuestion("pick", "Which action fits the task?", new Dictionary<string, string?>
                {
                    ["edit"] = "change a file",
                    ["read"] = "inspect a file"
                })]);

        public override string Fallback(string input) => "fallback";

        /// <summary>The threshold the runner passed, as the last call saw it.</summary>
        public double? SeenThreshold { get; private set; }

        public override DecisionInterpretation<string>? Interpret(string input, DecisionResult result, double threshold)
        {
            SeenThreshold = threshold;
            if (ThrowInInterpret) throw new InvalidOperationException("boom");
            if (InterpretNull) return null;
            var answer = result.Answers["pick"];
            return new DecisionInterpretation<string>(answer.Choice!, answer.Confidence ?? 0);
        }
    }

    private static string ChoiceResponse(double confidence, string choice = "edit") => $$"""
        { "model": "jev-1.13.0",
          "answers": { "pick": { "type": "choice", "choice": "{{choice}}", "confidence": {{confidence.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                                 "probabilities": { "edit": 0.5, "read": 0.5 } } },
          "usage": { "input_tokens": 5, "output_tokens": 1 } }
        """;

    private static JevClient Client(FakeJevHandler handler) => new(new HttpClient(handler), Key, "jev-latest");

    /// <summary><paramref name="settings"/> (default <c>new JevSettings()</c>) with the user's <c>jev.enabled: true</c> opt-in.</summary>
    private static JevSettings OptedIn(JevSettings? settings = null) => (settings ?? new JevSettings()) with { Enabled = true };

    /// <summary>An opted-in runner around a working client; tests of the opt-in gate build their runner directly.</summary>
    private static DecisionRunner Runner(FakeJevHandler handler, CapturingDiagnostics diagnostics, JevSettings? settings = null,
        TimeProvider? time = null) =>
        new(Client(handler), OptedIn(settings), diagnostics.LoggerFor<DecisionRunner>(), time ?? TimeProvider.System);

    /// <summary>The runner factory as the container builds it: the Jev engine factory over <paramref name="handler"/>.</summary>
    private static DecisionRunnerFactory Factory(FakeJevHandler handler, CapturingDiagnostics diagnostics) =>
        new(diagnostics.LoggerFor<DecisionRunner>(), new JevEngineFactory(new HttpClient(handler), TimeProvider.System), TimeProvider.System);

    private static string SetTestKey()
    {
        string name = "CN_JEV_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, Key);
        return name;
    }

    private static TestPoint CountingPoint(DecisionPointId point, Action onBuild) => new(point)
    {
        BuildOverride = input =>
        {
            onBuild();
            return new DecisionRequest("Task: " + input,
                [new ChoiceQuestion("pick", "Which action fits the task?", new Dictionary<string, string?> { ["edit"] = "e", ["read"] = "r" })]);
        }
    };

    private static JevSettings WithPointEnabled(DecisionPointId point, bool? enabled, JevSettings? baseSettings = null)
    {
        var settings = baseSettings ?? OptedIn();
        var pointSettings = new JevDecisionPointSettings(Enabled: enabled);
        return point switch
        {
            DecisionPointId.SearchRerank => settings with { Search = new JevSearchSettings(pointSettings) },
            DecisionPointId.SubagentRoute => settings with { Subagent = new JevSubagentSettings(pointSettings) },
            DecisionPointId.SkillHint => settings with { Skill = new JevSkillSettings(pointSettings) },
            DecisionPointId.HookAskBrake => settings with { Hook = new JevHookSettings(pointSettings) },
            DecisionPointId.ClaudeDialog => settings with { Claude = new JevClaudeSettings(pointSettings) },
            DecisionPointId.InputEscalate => settings with { Input = new JevInputSettings(Escalate: pointSettings) },
            DecisionPointId.InputReply => settings with { Input = new JevInputSettings(Reply: pointSettings) },
            DecisionPointId.AgyDialog => settings with { Agy = new JevAgySettings(pointSettings) },
            _ => throw new ArgumentOutOfRangeException(nameof(point))
        };
    }

    [Fact]
    public async Task Run_ConfidentAnswer_UsesInterpretedValueAndLogsOnce()
    {
        string folder = Directory.CreateTempSubdirectory("cn-jevlog-").FullName;
        try
        {
            var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
            var log = new DiagnosticsLog(folder, "s1");

            var decision = await new DecisionRunner(Client(handler), OptedIn(), log.LoggerFor<DecisionRunner>(), TimeProvider.System)
                .RunAsync(new TestPoint(), "fix the bug", CancellationToken.None);
            log.Dispose();

            Assert.Equal("edit", decision.Value);
            Assert.False(decision.FallbackUsed);
            Assert.Null(decision.FallbackReason);
            Assert.Equal(0.9, decision.Confidence);
            Assert.Equal("jev-1.13.0", decision.Model);
            Assert.Equal(1, handler.RequestCount);

            string line = Assert.Single(File.ReadAllLines(log.FilePath));
            Assert.DoesNotContain(Key, line);
            Assert.DoesNotContain("Bearer", line);
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            Assert.Equal("jev", root.GetProperty("kind").GetString());
            Assert.Equal("subagent.route", root.GetProperty("point").GetString());
            Assert.Equal("jev-1.13.0", root.GetProperty("model").GetString());
            Assert.Equal("edit", root.GetProperty("answers").GetProperty("pick").GetProperty("choice").GetString());
            Assert.Equal(0.9, root.GetProperty("confidence").GetDouble());
            Assert.Equal("edit", root.GetProperty("chosen").GetString());
            Assert.False(root.GetProperty("fallbackUsed").GetBoolean());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("fallbackReason").ValueKind);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>Each point has its own threshold; without one the default 0.7 applies.</summary>
    [Theory]
    [InlineData(DecisionPointId.SearchRerank, 0.61, true)]
    [InlineData(DecisionPointId.SubagentRoute, 0.62, true)]
    [InlineData(DecisionPointId.SkillHint, 0.63, true)]
    [InlineData(DecisionPointId.HookAskBrake, 0.64, true)]
    [InlineData(DecisionPointId.ClaudeDialog, 0.65, true)]
    [InlineData(DecisionPointId.InputEscalate, 0.66, true)]
    [InlineData(DecisionPointId.InputReply, 0.67, true)]
    [InlineData(DecisionPointId.AgyDialog, 0.68, true)]
    [InlineData(DecisionPointId.SubagentRoute, 0.7, false)]
    public async Task Run_ConfidenceAtThePointsThreshold_IsUsed_AndJustBelowFallsBackAsLowConfidence(DecisionPointId point,
        double threshold, bool configured)
    {
        var settings = configured
            ? new JevSettings(
                Search: new JevSearchSettings(new JevDecisionPointSettings(0.61)),
                Subagent: new JevSubagentSettings(new JevDecisionPointSettings(0.62)),
                Skill: new JevSkillSettings(new JevDecisionPointSettings(0.63)),
                Hook: new JevHookSettings(new JevDecisionPointSettings(0.64)),
                Claude: new JevClaudeSettings(new JevDecisionPointSettings(0.65)),
                Agy: new JevAgySettings(new JevDecisionPointSettings(0.68)),
                Input: new JevInputSettings(new JevDecisionPointSettings(0.66), new JevDecisionPointSettings(0.67)))
            : null;
        var diagnostics = new CapturingDiagnostics();

        var atPoint = new TestPoint(point);
        var at = await Runner(FakeJevHandler.Json(ChoiceResponse(threshold)), diagnostics, settings)
            .RunAsync(atPoint, "x", CancellationToken.None);
        var below = await Runner(FakeJevHandler.Json(ChoiceResponse(threshold - 0.005)), diagnostics, settings)
            .RunAsync(new TestPoint(point), "x", CancellationToken.None);

        Assert.Equal(("edit", false), (at.Value, at.FallbackUsed));
        // The point's Interpret sees its threshold, so a point that combines parts can keep only the confident ones.
        Assert.Equal(threshold, atPoint.SeenThreshold);
        Assert.Equal(("fallback", DecisionFallbackReasons.LowConfidence), (below.Value, below.FallbackReason));
        // A low-confidence fallback still logs Jev's answers, model and confidence.
        var log = Assert.IsType<DecisionLogEntry>(diagnostics.Events[^1].Fields);
        Assert.Equal("jev-1.13.0", log.Model);
        Assert.Equal(threshold - 0.005, log.Confidence);
        Assert.Equal("fallback", log.Chosen?.GetString());
        Assert.NotNull(log.Answers);
    }

    [Theory]
    [InlineData(DecisionPointId.SearchRerank, "search.rerank")]
    [InlineData(DecisionPointId.SubagentRoute, "subagent.route")]
    [InlineData(DecisionPointId.SkillHint, "skill.hint")]
    [InlineData(DecisionPointId.HookAskBrake, "hook.askBrake")]
    [InlineData(DecisionPointId.ClaudeDialog, "claude.dialog")]
    [InlineData(DecisionPointId.InputEscalate, "input.escalate")]
    [InlineData(DecisionPointId.InputReply, "input.reply")]
    [InlineData(DecisionPointId.AgyDialog, "agy.dialog")]
    public async Task Run_PointDisabled_FallsBackWithoutRequestAndLogsDisabled(DecisionPointId point, string name)
    {
        var settings = WithPointEnabled(point, false);
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        int builds = 0;
        var testPoint = CountingPoint(point, () => builds++);
        var decisions = Runner(handler, diagnostics, settings);

        var decision = await decisions.RunAsync(testPoint, "x", CancellationToken.None);

        Assert.False(decisions.EnabledFor(testPoint));
        Assert.Equal("fallback", decision.Value);
        Assert.True(decision.FallbackUsed);
        Assert.Equal(DecisionFallbackReasons.Disabled, decision.FallbackReason);
        Assert.Null(decision.Confidence);
        Assert.Null(decision.Model);
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(0, builds);
        var log = diagnostics.Single();
        Assert.Equal(name, log.Point);
        Assert.True(log.FallbackUsed);
        Assert.Equal("disabled", log.FallbackReason);
        Assert.Null(log.Model);
        Assert.Null(log.Answers);
        Assert.Null(log.Confidence);
        Assert.Equal("fallback", log.Chosen?.GetString());

        // Every other point still asks Jev.
        foreach (var other in Enum.GetValues<DecisionPointId>().Where(p => p != point))
        {
            var otherHandler = FakeJevHandler.Json(ChoiceResponse(0.9));
            var otherDecision = await Runner(otherHandler, new CapturingDiagnostics(), settings)
                .RunAsync(new TestPoint(other), "x", CancellationToken.None);
            Assert.False(otherDecision.FallbackUsed);
            Assert.Equal(1, otherHandler.RequestCount);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task Run_NotOptedIn_WithWorkingClient_LogsDisabledOncePerPointAndSendsNothing(bool? enabled)
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        int builds = 0;
        // Every point is explicitly enabled: without the user opt-in that still sends nothing.
        var settings = new JevSettings(
            Search: new JevSearchSettings(new JevDecisionPointSettings(Enabled: true)),
            Subagent: new JevSubagentSettings(new JevDecisionPointSettings(Enabled: true)),
            Skill: new JevSkillSettings(new JevDecisionPointSettings(Enabled: true)),
            Hook: new JevHookSettings(new JevDecisionPointSettings(Enabled: true)),
            Enabled: enabled,
            Claude: new JevClaudeSettings(new JevDecisionPointSettings(Enabled: true)),
            Agy: new JevAgySettings(new JevDecisionPointSettings(Enabled: true)),
            Input: new JevInputSettings(new JevDecisionPointSettings(Enabled: true), new JevDecisionPointSettings(Enabled: true)));
        var decisions = new DecisionRunner(Client(handler), settings, diagnostics.LoggerFor<DecisionRunner>(), TimeProvider.System);

        foreach (var point in Enum.GetValues<DecisionPointId>())
        {
            var testPoint = CountingPoint(point, () => builds++);
            var decision = await decisions.RunAsync(testPoint, "x", CancellationToken.None);

            Assert.False(decisions.EnabledFor(testPoint));
            Assert.Equal("fallback", decision.Value);
            Assert.True(decision.FallbackUsed);
            Assert.Equal(DecisionFallbackReasons.Disabled, decision.FallbackReason);
            Assert.Null(decision.Confidence);
            Assert.Null(decision.Model);
        }

        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(0, builds);
        Assert.Equal(["search.rerank", "subagent.route", "skill.hint", "hook.askBrake", "claude.dialog", "input.escalate", "input.reply", "agy.dialog"],
            diagnostics.Events.Select(e => Assert.IsType<DecisionLogEntry>(e.Fields).Point));
        Assert.All(diagnostics.Events, e =>
        {
            Assert.Equal("jev", e.Kind);
            var log = Assert.IsType<DecisionLogEntry>(e.Fields);
            Assert.True(log.FallbackUsed);
            Assert.Equal("disabled", log.FallbackReason);
            Assert.Null(log.Model);
            Assert.Null(log.Answers);
            Assert.Null(log.Confidence);
            Assert.Equal("fallback", log.Chosen?.GetString());
        });
    }

    /// <summary>The opt-in and key count only from user settings; a project's copy of them sends nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_ProjectSettingsOptInAndKey_AreIgnored_AndSendNothing(bool inUserSettings)
    {
        string tempDir = Directory.CreateTempSubdirectory("codeninja_jev_").FullName;
        string projectDir = Path.Combine(tempDir, "project");
        string settingsFolder = inUserSettings ? Path.Combine(tempDir, "xdg", "codeninja") : Path.Combine(projectDir, ".codeninja");
        Directory.CreateDirectory(settingsFolder);
        Directory.CreateDirectory(Path.Combine(tempDir, "xdg"));
        Directory.CreateDirectory(Path.Combine(tempDir, "home"));
        string keyVar = SetTestKey();
        try
        {
            File.WriteAllText(Path.Combine(settingsFolder, "settings.json"),
                $$"""{ "jev": { "enabled": true, "apiKey": "${{{keyVar}}}" } }""");
            var stderr = new StringWriter();
            var settings = SinkLoggers.UnloggedSettings.Load(projectDir, xdgConfigHomeOverride: Path.Combine(tempDir, "xdg"),
                userHomeOverride: Path.Combine(tempDir, "home"), stderr: stderr);
            var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
            var diagnostics = new CapturingDiagnostics();

            var decisions = Factory(handler, diagnostics).Create(settings);
            var decision = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

            if (inUserSettings)
            {
                Assert.Equal(string.Empty, stderr.ToString());
                Assert.Equal("edit", decision.Value);
                Assert.Equal(Key, Assert.Single(handler.Requests).Headers.Authorization?.Parameter);
                Assert.Null(diagnostics.Single().FallbackReason);
            }
            else
            {
                Assert.Equal(DecisionFallbackReasons.Disabled, decision.FallbackReason);
                Assert.Equal(0, handler.RequestCount);
                Assert.Equal("disabled", diagnostics.Single().FallbackReason);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyVar, null);
            Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData("no-key", DecisionFallbackReasons.NoKey, 0)]
    [InlineData("blank-key", DecisionFallbackReasons.NoKey, 0)]
    [InlineData("timeout", DecisionFallbackReasons.Timeout, 1)]
    [InlineData("http-401", DecisionFallbackReasons.HttpError, 1)]
    [InlineData("http-529", DecisionFallbackReasons.HttpError, 1)]
    [InlineData("transport", DecisionFallbackReasons.HttpError, 1)]
    [InlineData("not-json", DecisionFallbackReasons.InvalidResponse, 1)]
    [InlineData("missing-answer", DecisionFallbackReasons.InvalidResponse, 1)]
    [InlineData("too-many-options", DecisionFallbackReasons.InvalidRequest, 0)]
    [InlineData("counting-question", DecisionFallbackReasons.InvalidRequest, 0)]
    [InlineData("filter-throws", DecisionFallbackReasons.FilterError, 0)]
    [InlineData("interpret-throws", DecisionFallbackReasons.InterpretError, 1)]
    [InlineData("interpret-null", DecisionFallbackReasons.NoInterpretation, 1)]
    public async Task Run_Failure_FallsBackWithItsReason_AfterAtMostOneRequest(string failure, string reason, int requests)
    {
        var handler = failure switch
        {
            "timeout" => FakeJevHandler.Hanging(),
            "http-401" => FakeJevHandler.Json("""{ "error": "x" }""", HttpStatusCode.Unauthorized),
            "http-529" => FakeJevHandler.Json("""{ "error": "x" }""", (HttpStatusCode)529),
            "transport" => new FakeJevHandler((_, _, _) => throw new HttpRequestException("connection refused")),
            "not-json" => FakeJevHandler.Json("{ not json"),
            "missing-answer" => FakeJevHandler.Json("""{ "model": "jev-1.13.0", "answers": { "other": { "type": "noul", "noul": 0.5 } } }"""),
            _ => FakeJevHandler.Json(ChoiceResponse(0.9))
        };
        var point = failure switch
        {
            "too-many-options" => new TestPoint
            {
                BuildOverride = _ => new DecisionRequest("s", [new ChoiceQuestion("pick", "Pick one.",
                    Enumerable.Range(0, 256).ToDictionary(i => $"o{i}", string? (i) => $"option {i}"))])
            },
            "counting-question" => new TestPoint { BuildOverride = _ => new DecisionRequest("s", [new NoulQuestion("n", "How many hits are relevant?")]) },
            "filter-throws" => new TestPoint { BuildOverride = _ => throw new InvalidOperationException("filter bug") },
            "interpret-throws" => new TestPoint { ThrowInInterpret = true },
            "interpret-null" => new TestPoint { InterpretNull = true },
            _ => new TestPoint()
        };
        var diagnostics = new CapturingDiagnostics();
        var decisions = failure switch
        {
            "no-key" => Factory(handler, diagnostics)
                .Create(new Settings(Jev: new JevSettings(ApiKey: "${CN_JEV_TEST_DEFINITELY_UNSET_VAR}", Enabled: true))),
            "blank-key" => Factory(handler, diagnostics)
                .Create(new Settings(Jev: new JevSettings(ApiKey: "   ", Enabled: true))),
            "timeout" => Runner(handler, diagnostics, new JevSettings(Timeout: 1)),
            _ => Runner(handler, diagnostics)
        };
        var stopwatch = Stopwatch.StartNew();

        var decision = await decisions.RunAsync(point, "x", CancellationToken.None);

        if (failure == "timeout") Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(4));
        Assert.Equal("fallback", decision.Value);
        Assert.True(decision.FallbackUsed);
        Assert.Equal(reason, decision.FallbackReason);
        Assert.Equal(requests, handler.RequestCount);
        var log = diagnostics.Single();
        Assert.True(log.FallbackUsed);
        Assert.Equal(reason, log.FallbackReason);
    }

    [Theory]
    [InlineData("before-start", 0)]
    [InlineData("during-request", 1)]
    [InlineData("point-disabled", 0)]
    [InlineData("not-opted-in", 0)]
    public async Task Run_CallerCancellation_PropagatesAndLogsCanceled(string when, int requests)
    {
        using var cts = new CancellationTokenSource();
        if (when != "during-request") cts.Cancel();
        var handler = when == "during-request"
            ? new FakeJevHandler(async (_, _, ct) =>
            {
                cts.Cancel();
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
                throw new InvalidOperationException("unreachable");
            })
            : FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        var decisions = when switch
        {
            "point-disabled" => Runner(handler, diagnostics, WithPointEnabled(DecisionPointId.SubagentRoute, false)),
            "not-opted-in" => new DecisionRunner(Client(handler), new JevSettings(), diagnostics.LoggerFor<DecisionRunner>(), TimeProvider.System),
            _ => Runner(handler, diagnostics, new JevSettings(Timeout: 30))
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => decisions.RunAsync(new TestPoint(), "x", cts.Token));

        Assert.Equal(requests, handler.RequestCount);
        Assert.Equal(DecisionFallbackReasons.Canceled, diagnostics.Single().FallbackReason);
    }

    /// <summary>
    /// <see cref="DecisionRunner.CanAsk"/> says whether a decision would send a request now: only with Jev on, the point
    /// on, an engine (a usable key) and no backoff; it sends and logs nothing itself.
    /// </summary>
    [Fact]
    public async Task CanAsk_NeedsThePointOn_AnEngine_AndNoBackoff()
    {
        var clock = new FakeClock();
        var diagnostics = new CapturingDiagnostics();
        var point = new TestPoint(DecisionPointId.InputReply);
        var working = FakeJevHandler.Json(ChoiceResponse(0.9));

        Assert.True(Runner(working, diagnostics).CanAsk(point));
        Assert.False(new DecisionRunner(null, OptedIn(), diagnostics.LoggerFor<DecisionRunner>(), TimeProvider.System).CanAsk(point));
        Assert.False(new DecisionRunner(Client(working), new JevSettings(), diagnostics.LoggerFor<DecisionRunner>(), TimeProvider.System).CanAsk(point));
        Assert.False(Runner(working, diagnostics, WithPointEnabled(DecisionPointId.InputReply, false)).CanAsk(point));
        Assert.True(Runner(working, diagnostics, WithPointEnabled(DecisionPointId.InputEscalate, false)).CanAsk(point));
        Assert.Equal(0, working.RequestCount);
        Assert.Empty(diagnostics.Events);

        // After a 401, for the rest of the runner's life, at every point.
        var rejected = Runner(FakeJevHandler.Json("""{ "error": "x" }""", HttpStatusCode.Unauthorized), diagnostics, time: clock);
        Assert.True(rejected.CanAsk(point));
        await rejected.RunAsync(new TestPoint(), "x", CancellationToken.None);
        clock.Advance(TimeSpan.FromDays(30));
        Assert.False(rejected.CanAsk(point));
        Assert.False(rejected.CanAsk(new TestPoint(DecisionPointId.InputEscalate)));

        // After a 429, until its delay (30 s without Retry-After) has passed.
        var limited = Runner(FakeJevHandler.Json("""{ "error": "x" }""", (HttpStatusCode)429), diagnostics, time: clock);
        await limited.RunAsync(new TestPoint(), "x", CancellationToken.None);
        Assert.False(limited.CanAsk(point));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(limited.CanAsk(point));
    }

    /// <summary>The fallback reasons of <paramref name="diagnostics"/>' decisions, in order.</summary>
    private static List<string?> Reasons(CapturingDiagnostics diagnostics) =>
        diagnostics.Events.Select(e => Assert.IsType<DecisionLogEntry>(e.Fields).FallbackReason).ToList();

    /// <summary>
    /// A 401 or 403 holds every later decision back for the rest of the runner's life: the failed one logs
    /// <c>http-error</c>, and each later one, at any point and however much later, logs <c>backoff</c> without a request.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Run_AfterA401Or403_EveryLaterDecisionLogsBackoff_AndSendsNothing(HttpStatusCode status)
    {
        var clock = new FakeClock();
        var handler = FakeJevHandler.Json("""{ "error": "x" }""", status);
        var diagnostics = new CapturingDiagnostics();
        var decisions = Runner(handler, diagnostics, time: clock);

        var first = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);
        clock.Advance(TimeSpan.FromDays(30));
        var later = new List<Decision<string>>();
        foreach (var point in Enum.GetValues<DecisionPointId>())
        {
            later.Add(await decisions.RunAsync(new TestPoint(point), "x", CancellationToken.None));
        }

        Assert.Equal(DecisionFallbackReasons.HttpError, first.FallbackReason);
        Assert.All(later, d => Assert.Equal(("fallback", true, DecisionFallbackReasons.Backoff), (d.Value, d.FallbackUsed, d.FallbackReason)));
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(["http-error", .. Enumerable.Repeat("backoff", Enum.GetValues<DecisionPointId>().Length)], Reasons(diagnostics));
        Assert.All(diagnostics.Events.Skip(1), e =>
        {
            var log = Assert.IsType<DecisionLogEntry>(e.Fields);
            Assert.Null(log.Model);
            Assert.Null(log.Answers);
            Assert.Null(log.Confidence);
            Assert.Equal("fallback", log.Chosen?.GetString());
        });
    }

    /// <summary>
    /// A 429 or 529 holds decisions back until its delay has passed, never waiting: the <c>Retry-After</c> value, else
    /// 30 s, clamped to 1 s–10 min. The first decision after it sends again.
    /// </summary>
    [Theory]
    [InlineData(429, 120, 120)]
    [InlineData(529, 45, 45)]
    [InlineData(429, null, 30)]
    [InlineData(529, null, 30)]
    [InlineData(429, 0, 1)]
    [InlineData(529, 3600, 600)]
    public async Task Run_AfterA429Or529_BacksOffUntilTheDelayHasPassed_ThenSendsAgain(int status, int? retryAfter, int delaySeconds)
    {
        var clock = new FakeClock();
        int calls = 0;
        var handler = new FakeJevHandler((_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) > 1) return Task.FromResult(FakeJevHandler.Response(ChoiceResponse(0.9)));
            var response = FakeJevHandler.Response("""{ "error": "slow down" }""", (HttpStatusCode)status);
            if (retryAfter is { } seconds) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            return Task.FromResult(response);
        });
        var diagnostics = new CapturingDiagnostics();
        var decisions = Runner(handler, diagnostics, time: clock);

        var failed = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);
        var stopwatch = Stopwatch.StartNew();
        var held = await decisions.RunAsync(new TestPoint(DecisionPointId.SearchRerank), "x", CancellationToken.None);
        stopwatch.Stop();
        clock.Advance(TimeSpan.FromSeconds(delaySeconds) - TimeSpan.FromMilliseconds(1));
        var stillHeld = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var sent = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.Equal(DecisionFallbackReasons.HttpError, failed.FallbackReason);
        Assert.Equal(DecisionFallbackReasons.Backoff, held.FallbackReason);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), "backoff only skips the request; it never waits");
        Assert.Equal(DecisionFallbackReasons.Backoff, stillHeld.FallbackReason);
        Assert.Equal(("edit", false), (sent.Value, sent.FallbackUsed));
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(["http-error", "backoff", "backoff", null], Reasons(diagnostics));
    }

    /// <summary>
    /// A shorter backoff never shortens a longer one: with two decisions in flight, the second's 401 holds requests back for
    /// good, and the first's later 429 (Retry-After 1 s) leaves that in place, so two seconds on nothing is sent.
    /// </summary>
    [Fact]
    public async Task Run_ALaterShorterBackoff_NeverShortensALongerOne()
    {
        var clock = new FakeClock();
        var firstArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var handler = new FakeJevHandler(async (_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) > 1) return FakeJevHandler.Response("""{ "error": "x" }""", HttpStatusCode.Unauthorized);
            firstArrived.SetResult();
            await release.Task;
            var limited = FakeJevHandler.Response("""{ "error": "slow down" }""", (HttpStatusCode)429);
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            return limited;
        });
        var diagnostics = new CapturingDiagnostics();
        var decisions = Runner(handler, diagnostics, new JevSettings(Timeout: 30), clock);

        var first = decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);
        await firstArrived.Task;
        var second = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);
        release.SetResult();
        var firstDecision = await first;
        clock.Advance(TimeSpan.FromSeconds(2));
        var next = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.Equal(DecisionFallbackReasons.HttpError, second.FallbackReason);
        Assert.Equal(DecisionFallbackReasons.HttpError, firstDecision.FallbackReason);
        Assert.Equal(DecisionFallbackReasons.Backoff, next.FallbackReason);
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(["http-error", "http-error", "backoff"], Reasons(diagnostics));
    }

    /// <summary>Any other failure (a 400 or 5xx other than 529, a transport error, a timeout, a bad body) holds nothing back.</summary>
    [Theory]
    [InlineData("http-400")]
    [InlineData("http-500")]
    [InlineData("http-503")]
    [InlineData("transport")]
    [InlineData("not-json")]
    [InlineData("timeout")]
    public async Task Run_OtherFailures_DoNotBackOff(string failure)
    {
        int calls = 0;
        var handler = new FakeJevHandler(async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref calls) > 1) return FakeJevHandler.Response(ChoiceResponse(0.9));
            switch (failure)
            {
                case "transport":
                    throw new HttpRequestException("connection refused");
                case "timeout":
                    await Task.Delay(System.Threading.Timeout.Infinite, ct);
                    throw new InvalidOperationException("unreachable");
                case "not-json":
                    return FakeJevHandler.Response("{ not json");
                default:
                    var response = FakeJevHandler.Response("""{ "error": "x" }""", (HttpStatusCode)int.Parse(failure[5..]));
                    response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
                    return response;
            }
        });
        var diagnostics = new CapturingDiagnostics();
        var decisions = Runner(handler, diagnostics, new JevSettings(Timeout: 1));

        var failed = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);
        var next = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.True(failed.FallbackUsed);
        Assert.NotEqual(DecisionFallbackReasons.Backoff, failed.FallbackReason);
        Assert.Equal(("edit", false), (next.Value, next.FallbackUsed));
        Assert.Equal(2, handler.RequestCount);
    }

    /// <summary>
    /// <c>backoff</c> comes after <c>invalid-request</c> and before the send: while backing off, a canceled, disabled,
    /// filter-failing or invalid decision keeps its own reason, and only a sendable one logs <c>backoff</c>.
    /// </summary>
    [Fact]
    public async Task Run_Backoff_IsCheckedAfterTheRequestIsBuiltAndChecked_AndBeforeTheSend()
    {
        var handler = FakeJevHandler.Json("""{ "error": "x" }""", HttpStatusCode.Unauthorized);
        var diagnostics = new CapturingDiagnostics();
        var decisions = Runner(handler, diagnostics, WithPointEnabled(DecisionPointId.HookAskBrake, false));
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => decisions.RunAsync(new TestPoint(), "x", canceled.Token));
        await decisions.RunAsync(new TestPoint(DecisionPointId.HookAskBrake), "x", CancellationToken.None);
        await decisions.RunAsync(new TestPoint { BuildOverride = _ => throw new InvalidOperationException("filter bug") }, "x", CancellationToken.None);
        await decisions.RunAsync(new TestPoint { BuildOverride = _ => new DecisionRequest("s", [new NoulQuestion("n", "How many hits are relevant?")]) },
            "x", CancellationToken.None);
        await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(["http-error", "canceled", "disabled", "filter-error", "invalid-request", "backoff"], Reasons(diagnostics));
    }

    [Fact]
    public async Task Run_FormatChosenFailure_DoesNotAlterSuccessOrFallbackResult()
    {
        var successDiagnostics = new CapturingDiagnostics();
        var successPoint = new TestPoint { ThrowInFormatChosen = true };
        var success = await Runner(FakeJevHandler.Json(ChoiceResponse(0.9)), successDiagnostics)
            .RunAsync(successPoint, "fix it", CancellationToken.None);

        Assert.Equal("edit", success.Value);
        Assert.False(success.FallbackUsed);
        Assert.Null(success.FallbackReason);
        Assert.Equal(0.9, success.Confidence);
        Assert.Equal("jev-1.13.0", success.Model);
        var successLog = successDiagnostics.Single();
        Assert.False(successLog.FallbackUsed);
        Assert.Null(successLog.Chosen);

        var fallbackDiagnostics = new CapturingDiagnostics();
        var fallbackPoint = new TestPoint { ThrowInFormatChosen = true };
        var fallback = await Runner(FakeJevHandler.Json(ChoiceResponse(0.2)), fallbackDiagnostics)
            .RunAsync(fallbackPoint, "fix it", CancellationToken.None);

        Assert.Equal("fallback", fallback.Value);
        Assert.True(fallback.FallbackUsed);
        Assert.Equal(DecisionFallbackReasons.LowConfidence, fallback.FallbackReason);
        Assert.Equal(0.2, fallback.Confidence);
        Assert.Equal("jev-1.13.0", fallback.Model);
        var fallbackLog = fallbackDiagnostics.Single();
        Assert.True(fallbackLog.FallbackUsed);
        Assert.Equal(DecisionFallbackReasons.LowConfidence, fallbackLog.FallbackReason);
        Assert.Null(fallbackLog.Chosen);
    }
}
