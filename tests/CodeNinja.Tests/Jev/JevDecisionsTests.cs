using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Config;
using CodeNinja.Jev;
using CodeNinja.Session;

namespace CodeNinja.Tests.Jev;

/// <summary>
/// <see cref="JevDecisions.RunAsync"/> over a throwaway decision point: confident answers, thresholds, the opt-in and
/// per-point gates, fail-open fallbacks and cancellation, each logged once.
/// </summary>
public class JevDecisionsTests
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

        public JevDecisionLogEntry Single()
        {
            var (kind, fields) = Assert.Single(Events);
            Assert.Equal("jev", kind);
            return Assert.IsType<JevDecisionLogEntry>(fields);
        }
    }

    /// <summary>
    /// Throwaway point: asks a choice between "edit" and "read" over a filtered input and returns the choice.
    /// </summary>
    private sealed class TestPoint : JevDecisionPoint<string, string>
    {
        public TestPoint(JevPoint point = JevPoint.SubagentRoute) : base(point)
        {
        }

        public Func<string, JevRequest>? BuildOverride { get; init; }
        public bool ThrowInInterpret { get; init; }
        public bool InterpretNull { get; init; }

        public override JsonTypeInfo<string>? ChosenTypeInfo => null;

        public override JevRequest BuildRequest(string input) =>
            BuildOverride?.Invoke(input) ?? new JevRequest(
                "Task: " + input.Trim(),
                [new ChoiceQuestion("pick", "Which action fits the task?", new Dictionary<string, string>
                {
                    ["edit"] = "change a file",
                    ["read"] = "inspect a file"
                })]);

        public override string Fallback(string input) => "fallback";

        public override JevInterpretation<string>? Interpret(string input, JevResult result)
        {
            if (ThrowInInterpret) throw new InvalidOperationException("boom");
            if (InterpretNull) return null;
            var answer = result.Answers["pick"];
            return new JevInterpretation<string>(answer.Choice!, answer.Confidence ?? 0);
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
    private static JevDecisions Runner(FakeJevHandler handler, CapturingDiagnostics diagnostics, JevSettings? settings = null) =>
        new(Client(handler), OptedIn(settings), diagnostics.LoggerFor<JevDecisions>());

    private static string SetTestKey()
    {
        string name = "CN_JEV_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, Key);
        return name;
    }

    private static TestPoint CountingPoint(JevPoint point, Action onBuild) => new(point)
    {
        BuildOverride = input =>
        {
            onBuild();
            return new JevRequest("Task: " + input,
                [new ChoiceQuestion("pick", "Which action fits the task?", new Dictionary<string, string> { ["edit"] = "e", ["read"] = "r" })]);
        }
    };

    private static JevSettings WithPointEnabled(JevPoint point, bool? enabled, JevSettings? baseSettings = null)
    {
        var settings = baseSettings ?? OptedIn();
        var pointSettings = new JevDecisionPointSettings(Enabled: enabled);
        return point switch
        {
            JevPoint.SearchRerank => settings with { Search = new JevSearchSettings(pointSettings) },
            JevPoint.SubagentRoute => settings with { Subagent = new JevSubagentSettings(pointSettings) },
            JevPoint.SkillHint => settings with { Skill = new JevSkillSettings(pointSettings) },
            JevPoint.HookAskBrake => settings with { Hook = new JevHookSettings(pointSettings) },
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

            var decision = await new JevDecisions(Client(handler), OptedIn(), log.LoggerFor<JevDecisions>())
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

    /// <summary>Each point has its own threshold (all four differ); without one the default 0.7 applies.</summary>
    [Theory]
    [InlineData(JevPoint.SearchRerank, 0.61, true)]
    [InlineData(JevPoint.SubagentRoute, 0.62, true)]
    [InlineData(JevPoint.SkillHint, 0.63, true)]
    [InlineData(JevPoint.HookAskBrake, 0.64, true)]
    [InlineData(JevPoint.SubagentRoute, 0.7, false)]
    public async Task Run_ConfidenceAtThePointsThreshold_IsUsed_AndJustBelowFallsBackAsLowConfidence(JevPoint point,
        double threshold, bool configured)
    {
        var settings = configured
            ? new JevSettings(
                Search: new JevSearchSettings(new JevDecisionPointSettings(0.61)),
                Subagent: new JevSubagentSettings(new JevDecisionPointSettings(0.62)),
                Skill: new JevSkillSettings(new JevDecisionPointSettings(0.63)),
                Hook: new JevHookSettings(new JevDecisionPointSettings(0.64)))
            : null;
        var diagnostics = new CapturingDiagnostics();

        var at = await Runner(FakeJevHandler.Json(ChoiceResponse(threshold)), diagnostics, settings)
            .RunAsync(new TestPoint(point), "x", CancellationToken.None);
        var below = await Runner(FakeJevHandler.Json(ChoiceResponse(threshold - 0.005)), diagnostics, settings)
            .RunAsync(new TestPoint(point), "x", CancellationToken.None);

        Assert.Equal(("edit", false), (at.Value, at.FallbackUsed));
        Assert.Equal(("fallback", JevFallbackReasons.LowConfidence), (below.Value, below.FallbackReason));
        // A low-confidence fallback still logs Jev's answers, model and confidence.
        var log = Assert.IsType<JevDecisionLogEntry>(diagnostics.Events[^1].Fields);
        Assert.Equal("jev-1.13.0", log.Model);
        Assert.Equal(threshold - 0.005, log.Confidence);
        Assert.Equal("fallback", log.Chosen);
        Assert.NotNull(log.Answers);
    }

    [Theory]
    [InlineData(JevPoint.SearchRerank, "search.rerank")]
    [InlineData(JevPoint.SubagentRoute, "subagent.route")]
    [InlineData(JevPoint.SkillHint, "skill.hint")]
    [InlineData(JevPoint.HookAskBrake, "hook.askBrake")]
    public async Task Run_PointDisabled_FallsBackWithoutRequestAndLogsDisabled(JevPoint point, string name)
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
        Assert.Equal(JevFallbackReasons.Disabled, decision.FallbackReason);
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
        Assert.Equal("fallback", log.Chosen);

        // Every other point still asks Jev.
        foreach (var other in Enum.GetValues<JevPoint>().Where(p => p != point))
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
            Enabled: enabled);
        var decisions = new JevDecisions(Client(handler), settings, diagnostics.LoggerFor<JevDecisions>());

        foreach (var point in Enum.GetValues<JevPoint>())
        {
            var testPoint = CountingPoint(point, () => builds++);
            var decision = await decisions.RunAsync(testPoint, "x", CancellationToken.None);

            Assert.False(decisions.EnabledFor(testPoint));
            Assert.Equal("fallback", decision.Value);
            Assert.True(decision.FallbackUsed);
            Assert.Equal(JevFallbackReasons.Disabled, decision.FallbackReason);
            Assert.Null(decision.Confidence);
            Assert.Null(decision.Model);
        }

        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(0, builds);
        Assert.Equal(["search.rerank", "subagent.route", "skill.hint", "hook.askBrake"],
            diagnostics.Events.Select(e => Assert.IsType<JevDecisionLogEntry>(e.Fields).Point));
        Assert.All(diagnostics.Events, e =>
        {
            Assert.Equal("jev", e.Kind);
            var log = Assert.IsType<JevDecisionLogEntry>(e.Fields);
            Assert.True(log.FallbackUsed);
            Assert.Equal("disabled", log.FallbackReason);
            Assert.Null(log.Model);
            Assert.Null(log.Answers);
            Assert.Null(log.Confidence);
            Assert.Equal("fallback", log.Chosen);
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

            var decisions = new JevDecisionsFactory(diagnostics.LoggerFor<JevDecisions>(), new HttpClient(handler)).Create(settings);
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
                Assert.Equal(JevFallbackReasons.Disabled, decision.FallbackReason);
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
    [InlineData("no-key", JevFallbackReasons.NoKey, 0)]
    [InlineData("blank-key", JevFallbackReasons.NoKey, 0)]
    [InlineData("timeout", JevFallbackReasons.Timeout, 1)]
    [InlineData("http-401", JevFallbackReasons.HttpError, 1)]
    [InlineData("http-529", JevFallbackReasons.HttpError, 1)]
    [InlineData("transport", JevFallbackReasons.HttpError, 1)]
    [InlineData("not-json", JevFallbackReasons.InvalidResponse, 1)]
    [InlineData("missing-answer", JevFallbackReasons.InvalidResponse, 1)]
    [InlineData("too-many-options", JevFallbackReasons.InvalidRequest, 0)]
    [InlineData("counting-question", JevFallbackReasons.InvalidRequest, 0)]
    [InlineData("filter-throws", JevFallbackReasons.FilterError, 0)]
    [InlineData("interpret-throws", JevFallbackReasons.InterpretError, 1)]
    [InlineData("interpret-null", JevFallbackReasons.NoInterpretation, 1)]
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
                BuildOverride = _ => new JevRequest("s", [new ChoiceQuestion("pick", "Pick one.",
                    Enumerable.Range(0, 256).ToDictionary(i => $"o{i}", i => $"option {i}"))])
            },
            "counting-question" => new TestPoint { BuildOverride = _ => new JevRequest("s", [new NoulQuestion("n", "How many hits are relevant?")]) },
            "filter-throws" => new TestPoint { BuildOverride = _ => throw new InvalidOperationException("filter bug") },
            "interpret-throws" => new TestPoint { ThrowInInterpret = true },
            "interpret-null" => new TestPoint { InterpretNull = true },
            _ => new TestPoint()
        };
        var diagnostics = new CapturingDiagnostics();
        var decisions = failure switch
        {
            "no-key" => new JevDecisionsFactory(diagnostics.LoggerFor<JevDecisions>(), new HttpClient(handler))
                .Create(new Settings(Jev: new JevSettings(ApiKey: "${CN_JEV_TEST_DEFINITELY_UNSET_VAR}", Enabled: true))),
            "blank-key" => new JevDecisionsFactory(diagnostics.LoggerFor<JevDecisions>(), new HttpClient(handler))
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
            "point-disabled" => Runner(handler, diagnostics, WithPointEnabled(JevPoint.SubagentRoute, false)),
            "not-opted-in" => new JevDecisions(Client(handler), new JevSettings(), diagnostics.LoggerFor<JevDecisions>()),
            _ => Runner(handler, diagnostics, new JevSettings(Timeout: 30))
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => decisions.RunAsync(new TestPoint(), "x", cts.Token));

        Assert.Equal(requests, handler.RequestCount);
        Assert.Equal(JevFallbackReasons.Canceled, diagnostics.Single().FallbackReason);
    }
}
