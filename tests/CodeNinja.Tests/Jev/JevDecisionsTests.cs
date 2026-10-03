using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Jev;
using CodeNinja.Session;

namespace CodeNinja.Tests.Jev;

public class JevDecisionsTests
{
    private const string Key = "sk-jev-secret-key-value";

    private sealed class CapturingDiagnostics : IHookDiagnostics
    {
        public List<(string Kind, object Fields)> Events { get; } = [];

        public void Write(string kind, object fields)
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
        new(Client(handler), OptedIn(settings), diagnostics);

    private static string SetTestKey()
    {
        string name = "CN_JEV_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, Key);
        return name;
    }

    private static void AssertNoKeyIn(object fields)
    {
        string json = JsonSerializer.Serialize(fields, fields.GetType(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(Key, json);
        Assert.DoesNotContain("Bearer", json);
    }

    [Fact]
    public async Task Run_ConfidentAnswer_UsesInterpretedValueAndLogsOnce()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();

        var decision = await Runner(handler, diagnostics).RunAsync(new TestPoint(), "fix the bug", CancellationToken.None);

        Assert.Equal("edit", decision.Value);
        Assert.False(decision.FallbackUsed);
        Assert.Null(decision.FallbackReason);
        Assert.Equal(0.9, decision.Confidence);
        Assert.Equal("jev-1.13.0", decision.Model);
        Assert.Equal(1, handler.RequestCount);

        var log = diagnostics.Single();
        Assert.Equal("subagent.route", log.Point);
        Assert.Equal("jev-1.13.0", log.Model);
        Assert.Equal(0.9, log.Confidence);
        Assert.Equal("edit", log.Chosen);
        Assert.False(log.FallbackUsed);
        Assert.Null(log.FallbackReason);
        Assert.Equal("edit", log.Answers!.Value.GetProperty("pick").GetProperty("choice").GetString());
        AssertNoKeyIn(log);
    }

    [Fact]
    public async Task Run_LowConfidence_FallsBackButLogsAnswersModelAndConfidence()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.5));
        var diagnostics = new CapturingDiagnostics();

        var decision = await Runner(handler, diagnostics).RunAsync(new TestPoint(), "fix the bug", CancellationToken.None);

        Assert.Equal("fallback", decision.Value);
        Assert.True(decision.FallbackUsed);
        Assert.Equal(JevFallbackReasons.LowConfidence, decision.FallbackReason);
        Assert.Equal(0.5, decision.Confidence);

        var log = diagnostics.Single();
        Assert.True(log.FallbackUsed);
        Assert.Equal("low-confidence", log.FallbackReason);
        Assert.Equal("jev-1.13.0", log.Model);
        Assert.Equal(0.5, log.Confidence);
        Assert.Equal("fallback", log.Chosen);
        Assert.NotNull(log.Answers);
    }

    [Fact]
    public async Task Run_ConfidenceEqualToThreshold_Passes()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.7));
        var decision = await Runner(handler, new CapturingDiagnostics()).RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.False(decision.FallbackUsed);
    }

    [Fact]
    public async Task Run_ThresholdReadFromSubagentRouteSetting()
    {
        var settings = new JevSettings(Subagent: new JevSubagentSettings(new JevDecisionPointSettings(0.95)));
        var diagnostics = new CapturingDiagnostics();

        var strict = await Runner(FakeJevHandler.Json(ChoiceResponse(0.9)), diagnostics, settings)
            .RunAsync(new TestPoint(JevPoint.SubagentRoute), "x", CancellationToken.None);
        Assert.Equal(JevFallbackReasons.LowConfidence, strict.FallbackReason);

        var lenient = await Runner(FakeJevHandler.Json(ChoiceResponse(0.6)), diagnostics,
                settings with { Subagent = new JevSubagentSettings(new JevDecisionPointSettings(0.5)) })
            .RunAsync(new TestPoint(JevPoint.SubagentRoute), "x", CancellationToken.None);
        Assert.False(lenient.FallbackUsed);

        // Another point's threshold does not apply to subagent.route.
        var otherPoint = await Runner(FakeJevHandler.Json(ChoiceResponse(0.9)), diagnostics,
                new JevSettings(Search: new JevSearchSettings(new JevDecisionPointSettings(0.99))))
            .RunAsync(new TestPoint(JevPoint.SubagentRoute), "x", CancellationToken.None);
        Assert.False(otherPoint.FallbackUsed);
    }

    [Theory]
    [InlineData(JevPoint.SearchRerank, 0.61)]
    [InlineData(JevPoint.SubagentRoute, 0.62)]
    [InlineData(JevPoint.SkillHint, 0.63)]
    [InlineData(JevPoint.HookAskBrake, 0.64)]
    public void ThresholdFor_EachPointReadsItsOwnSetting(JevPoint point, double expected)
    {
        var settings = new JevSettings(
            Search: new JevSearchSettings(new JevDecisionPointSettings(0.61)),
            Subagent: new JevSubagentSettings(new JevDecisionPointSettings(0.62)),
            Skill: new JevSkillSettings(new JevDecisionPointSettings(0.63)),
            Hook: new JevHookSettings(new JevDecisionPointSettings(0.64)));

        Assert.Equal(expected, new JevDecisions(null, settings, null).ThresholdFor(new TestPoint(point)));
    }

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
        var testPoint = new TestPoint(point)
        {
            BuildOverride = input =>
            {
                builds++;
                return new JevRequest("Task: " + input,
                    [new ChoiceQuestion("pick", "Which action fits the task?", new Dictionary<string, string> { ["edit"] = "e", ["read"] = "r" })]);
            }
        };
        var decisions = Runner(handler, diagnostics, settings);

        var decision = await decisions.RunAsync(testPoint, "x", CancellationToken.None);

        Assert.True(decisions.IsEnabled);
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

    [Fact]
    public async Task Run_PointDisabledWithNoKey_LogsDisabledNotNoKey()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        var jev = WithPointEnabled(JevPoint.SubagentRoute, false,
            new JevSettings(ApiKey: "${CN_JEV_TEST_DEFINITELY_UNSET_VAR}", Enabled: true));
        var decisions = JevDecisions.Create(new Settings(Jev: jev), diagnostics, new HttpClient(handler));

        var decision = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.False(decisions.IsEnabled);
        Assert.Equal(JevFallbackReasons.Disabled, decision.FallbackReason);
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal("disabled", diagnostics.Single().FallbackReason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task Run_PointEnabledOrUnset_AsksJev(bool? enabled)
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        var decisions = Runner(handler, diagnostics, WithPointEnabled(JevPoint.SubagentRoute, enabled));

        var decision = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.True(decisions.EnabledFor(new TestPoint()));
        Assert.False(decision.FallbackUsed);
        Assert.Equal("edit", decision.Value);
        Assert.Equal(1, handler.RequestCount);
        Assert.Null(diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task Run_PointDisabledAndCallerCancelled_ThrowsAndLogsCancelled()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Runner(handler, diagnostics, WithPointEnabled(JevPoint.SubagentRoute, false))
                .RunAsync(new TestPoint(), "x", cts.Token));

        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(JevFallbackReasons.Cancelled, diagnostics.Single().FallbackReason);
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
        var decisions = new JevDecisions(Client(handler), settings, diagnostics);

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

        Assert.False(decisions.IsEnabled);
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

    [Fact]
    public async Task Run_NullSettings_FallsBackDisabledWithoutRequest()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        var decisions = new JevDecisions(Client(handler), null, diagnostics);

        var decision = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.False(decisions.IsEnabled);
        Assert.False(decisions.EnabledFor(new TestPoint()));
        Assert.Equal("fallback", decision.Value);
        Assert.Equal(JevFallbackReasons.Disabled, decision.FallbackReason);
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal("disabled", diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task Run_OptedIn_AsksJev()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        var decisions = new JevDecisions(Client(handler), new JevSettings(Enabled: true), diagnostics);

        var decision = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.True(decisions.IsEnabled);
        Assert.True(decisions.EnabledFor(new TestPoint()));
        Assert.False(decision.FallbackUsed);
        Assert.Equal("edit", decision.Value);
        Assert.Equal(1, handler.RequestCount);
        Assert.Null(diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task Run_NotOptedInAndCallerCancelled_ThrowsAndLogsCancelled()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new JevDecisions(Client(handler), new JevSettings(), diagnostics).RunAsync(new TestPoint(), "x", cts.Token));

        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(JevFallbackReasons.Cancelled, diagnostics.Single().FallbackReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_NotOptedIn_LogsDisabledBeforeNoKey_AndBuildsNoClient(bool keySet)
    {
        string keyVar = keySet ? SetTestKey() : "CN_JEV_TEST_DEFINITELY_UNSET_VAR";
        try
        {
            var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
            var diagnostics = new CapturingDiagnostics();
            var jev = new JevSettings(ApiKey: "${" + keyVar + "}");

            var decisions = JevDecisions.Create(new Settings(Jev: jev), diagnostics, new HttpClient(handler));
            var decision = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

            Assert.False(decisions.IsEnabled);
            Assert.Equal(JevFallbackReasons.Disabled, decision.FallbackReason);
            Assert.Equal(0, handler.RequestCount);
            Assert.Equal("disabled", diagnostics.Single().FallbackReason);

            // The same settings with the opt-in: a set key asks Jev, an unset one falls back with no-key.
            var optedIn = JevDecisions.Create(new Settings(Jev: jev with { Enabled = true }), null, new HttpClient(handler));
            var asked = await optedIn.RunAsync(new TestPoint(), "x", CancellationToken.None);

            Assert.Equal(keySet, optedIn.IsEnabled);
            Assert.Equal(keySet ? null : JevFallbackReasons.NoKey, asked.FallbackReason);
            Assert.Equal(keySet ? 1 : 0, handler.RequestCount);
        }
        finally
        {
            if (keySet) Environment.SetEnvironmentVariable(keyVar, null);
        }
    }

    [Fact]
    public async Task Create_NoJevSettings_IsDisabled()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();

        var decisions = JevDecisions.Create(new Settings(), diagnostics, new HttpClient(handler));
        var decision = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.False(decisions.IsEnabled);
        Assert.Equal(JevFallbackReasons.Disabled, decision.FallbackReason);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task Run_UserSettingsOptInLoadedFromXdgFile_AsksJev()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_jev_" + Guid.NewGuid().ToString("N"));
        string projectDir = Path.Combine(tempDir, "project");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(Path.Combine(tempDir, "xdg", "codeninja"));
        Directory.CreateDirectory(Path.Combine(tempDir, "home"));
        string keyVar = SetTestKey();
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "xdg", "codeninja", "settings.json"),
                $$"""{ "jev": { "enabled": true, "apiKey": "${{{keyVar}}}" } }""");
            var stderr = new StringWriter();
            var settings = SettingsLoader.Load(projectDir, xdgConfigHomeOverride: Path.Combine(tempDir, "xdg"),
                userHomeOverride: Path.Combine(tempDir, "home"), stderr: stderr);
            var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
            var diagnostics = new CapturingDiagnostics();

            var decisions = JevDecisions.Create(settings, diagnostics, new HttpClient(handler));
            var decision = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

            Assert.Equal(string.Empty, stderr.ToString());
            Assert.True(decisions.IsEnabled);
            Assert.False(decision.FallbackUsed);
            Assert.Equal("edit", decision.Value);
            Assert.Equal(1, handler.RequestCount);
            Assert.Equal(Key, handler.Requests[0].Headers.Authorization?.Parameter);
            Assert.Null(diagnostics.Single().FallbackReason);
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyVar, null);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Run_ProjectSettingsOptInAndKey_AreIgnored_AndSendNothing()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_jev_" + Guid.NewGuid().ToString("N"));
        string projectDir = Path.Combine(tempDir, "project");
        Directory.CreateDirectory(Path.Combine(projectDir, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(tempDir, "xdg"));
        Directory.CreateDirectory(Path.Combine(tempDir, "home"));
        string keyVar = SetTestKey();
        try
        {
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.json"),
                $$"""{ "jev": { "enabled": true, "apiKey": "${{{keyVar}}}" } }""");
            var settings = SettingsLoader.Load(projectDir, xdgConfigHomeOverride: Path.Combine(tempDir, "xdg"),
                userHomeOverride: Path.Combine(tempDir, "home"), stderr: new StringWriter());
            var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
            var diagnostics = new CapturingDiagnostics();

            var decisions = JevDecisions.Create(settings, diagnostics, new HttpClient(handler));
            var decision = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

            Assert.False(decisions.IsEnabled);
            Assert.Equal(JevFallbackReasons.Disabled, decision.FallbackReason);
            Assert.Equal(0, handler.RequestCount);
            Assert.Equal("disabled", diagnostics.Single().FallbackReason);
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyVar, null);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Run_EnabledFalseLoadedFromSettingsFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_jev_" + Guid.NewGuid().ToString("N"));
        string projectDir = Path.Combine(tempDir, "project");
        Directory.CreateDirectory(Path.Combine(projectDir, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(tempDir, "xdg", "codeninja"));
        Directory.CreateDirectory(Path.Combine(tempDir, "home"));
        string keyVar = SetTestKey();
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "xdg", "codeninja", "settings.json"),
                $$"""{ "jev": { "enabled": true, "apiKey": "${{{keyVar}}}" } }""");
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.json"),
                """{ "jev": { "skill": { "hint": { "enabled": false } } } }""");
            var settings = SettingsLoader.Load(projectDir, xdgConfigHomeOverride: Path.Combine(tempDir, "xdg"),
                userHomeOverride: Path.Combine(tempDir, "home"));
            var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
            var diagnostics = new CapturingDiagnostics();

            var decisions = JevDecisions.Create(settings, diagnostics, new HttpClient(handler));
            var disabled = await decisions.RunAsync(new TestPoint(JevPoint.SkillHint), "x", CancellationToken.None);

            Assert.Equal(JevFallbackReasons.Disabled, disabled.FallbackReason);
            Assert.Equal(0, handler.RequestCount);
            var log = diagnostics.Single();
            Assert.Equal("skill.hint", log.Point);
            Assert.True(log.FallbackUsed);
            Assert.Equal("disabled", log.FallbackReason);

            var route = await decisions.RunAsync(new TestPoint(JevPoint.SubagentRoute), "x", CancellationToken.None);
            Assert.False(route.FallbackUsed);
            Assert.Equal(1, handler.RequestCount);
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyVar, null);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Run_HugeTimeoutSetting_StillYieldsNormalDecision()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();

        var decision = await Runner(handler, diagnostics, new JevSettings(Timeout: int.MaxValue))
            .RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.False(decision.FallbackUsed);
        Assert.Equal("edit", decision.Value);
        Assert.False(diagnostics.Single().FallbackUsed);
    }

    [Fact]
    public async Task Run_ThresholdLoadedFromSettingsFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_jev_" + Guid.NewGuid().ToString("N"));
        string projectDir = Path.Combine(tempDir, "project");
        Directory.CreateDirectory(Path.Combine(projectDir, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(tempDir, "xdg", "codeninja"));
        Directory.CreateDirectory(Path.Combine(tempDir, "home"));
        string keyVar = SetTestKey();
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "xdg", "codeninja", "settings.json"),
                $$"""{ "jev": { "enabled": true, "apiKey": "${{{keyVar}}}" } }""");
            File.WriteAllText(Path.Combine(projectDir, ".codeninja", "settings.json"),
                """{ "jev": { "subagent": { "route": { "threshold": 0.95 } } } }""");
            var settings = SettingsLoader.Load(projectDir, xdgConfigHomeOverride: Path.Combine(tempDir, "xdg"),
                userHomeOverride: Path.Combine(tempDir, "home"));
            var handler = FakeJevHandler.Json(ChoiceResponse(0.9));

            var decisions = JevDecisions.Create(settings, new CapturingDiagnostics(), new HttpClient(handler));
            var decision = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

            Assert.Equal(0.95, decisions.ThresholdFor(new TestPoint()));
            Assert.Equal(0.7, decisions.ThresholdFor(new TestPoint(JevPoint.SkillHint)));
            Assert.Equal(JevFallbackReasons.LowConfidence, decision.FallbackReason);
            Assert.Equal(1, handler.RequestCount);
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyVar, null);
            Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData("${CN_JEV_TEST_DEFINITELY_UNSET_VAR}")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Run_NoKey_FallsBackWithoutRequestAndLogs(string apiKey)
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        var decisions = JevDecisions.Create(new Settings(Jev: new JevSettings(ApiKey: apiKey, Enabled: true)), diagnostics,
            new HttpClient(handler));

        var decision = await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.False(decisions.IsEnabled);
        Assert.Equal("fallback", decision.Value);
        Assert.Equal(JevFallbackReasons.NoKey, decision.FallbackReason);
        Assert.Equal(0, handler.RequestCount);
        var log = diagnostics.Single();
        Assert.Equal("no-key", log.FallbackReason);
        Assert.True(log.FallbackUsed);
        Assert.Null(log.Model);
    }

    [Fact]
    public async Task Run_Timeout_FallsBackWithinAboutTheTimeout()
    {
        var handler = FakeJevHandler.Hanging();
        var diagnostics = new CapturingDiagnostics();
        var stopwatch = Stopwatch.StartNew();

        var decision = await Runner(handler, diagnostics, new JevSettings(Timeout: 1))
            .RunAsync(new TestPoint(), "x", CancellationToken.None);

        stopwatch.Stop();
        Assert.Equal(JevFallbackReasons.Timeout, decision.FallbackReason);
        Assert.Equal("fallback", decision.Value);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(4));
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal("timeout", diagnostics.Single().FallbackReason);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(422)]
    [InlineData(429)]
    [InlineData(529)]
    [InlineData(500)]
    public async Task Run_HttpError_FallsBackAfterExactlyOneRequest(int status)
    {
        var handler = FakeJevHandler.Json("""{ "error": "x" }""", (HttpStatusCode)status);
        var diagnostics = new CapturingDiagnostics();

        var decision = await Runner(handler, diagnostics).RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.Equal(JevFallbackReasons.HttpError, decision.FallbackReason);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal("http-error", diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task Run_TransportFailure_FallsBackAsHttpError()
    {
        var handler = new FakeJevHandler((_, _, _) => throw new HttpRequestException("connection refused"));
        var decision = await Runner(handler, new CapturingDiagnostics()).RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.Equal(JevFallbackReasons.HttpError, decision.FallbackReason);
        Assert.Equal(1, handler.RequestCount);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{ "model": "jev-1.13.0", "answers": { "other": { "type": "noul", "noul": 0.5 } } }""")]
    public async Task Run_BadBody_FallsBackAsInvalidResponse(string body)
    {
        var handler = FakeJevHandler.Json(body);
        var diagnostics = new CapturingDiagnostics();

        var decision = await Runner(handler, diagnostics).RunAsync(new TestPoint(), "x", CancellationToken.None);

        Assert.Equal(JevFallbackReasons.InvalidResponse, decision.FallbackReason);
        Assert.Equal("invalid-response", diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task Run_TooManyChoiceOptions_FallsBackWithoutRequest()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        var point = new TestPoint
        {
            BuildOverride = _ => new JevRequest("s", [new ChoiceQuestion("pick", "Pick one.",
                Enumerable.Range(0, 256).ToDictionary(i => $"o{i}", i => $"option {i}"))])
        };

        var decision = await Runner(handler, diagnostics).RunAsync(point, "x", CancellationToken.None);

        Assert.Equal(JevFallbackReasons.InvalidRequest, decision.FallbackReason);
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal("invalid-request", diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task Run_CountingQuestion_FallsBackWithoutRequest()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var point = new TestPoint
        {
            BuildOverride = _ => new JevRequest("s", [new NoulQuestion("n", "How many hits are relevant?")])
        };

        var decision = await Runner(handler, new CapturingDiagnostics()).RunAsync(point, "x", CancellationToken.None);

        Assert.Equal(JevFallbackReasons.InvalidRequest, decision.FallbackReason);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task Run_OversizedState_SendsTruncatedStateWithinBudget()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        string bigInput = new string('x', 100 * 1024);

        var decision = await Runner(handler, new CapturingDiagnostics()).RunAsync(new TestPoint(), bigInput, CancellationToken.None);

        Assert.False(decision.FallbackUsed);
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        string sentState = body.RootElement.GetProperty("state").GetString()!;
        Assert.EndsWith(JevLimits.TruncationMarker, sentState);
        int longestQuestion = body.RootElement.GetProperty("questions").EnumerateObject()
            .Max(q => Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(q.Name) + ":" + q.Value.GetRawText()));
        Assert.True(Encoding.UTF8.GetByteCount(sentState) + longestQuestion <= JevLimits.MaxStateAndQuestionBytes);
    }

    [Fact]
    public async Task Run_CallerCancelsBeforeStart_PropagatesWithoutRequest()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var diagnostics = new CapturingDiagnostics();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Runner(handler, diagnostics).RunAsync(new TestPoint(), "x", cts.Token));

        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(JevFallbackReasons.Cancelled, diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task Run_CallerCancelsDuringRequest_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeJevHandler(async (_, _, ct) =>
        {
            cts.Cancel();
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var diagnostics = new CapturingDiagnostics();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Runner(handler, diagnostics, new JevSettings(Timeout: 30)).RunAsync(new TestPoint(), "x", cts.Token));

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(JevFallbackReasons.Cancelled, diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task Run_FilterThrows_FallsBackWithoutRequest()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var point = new TestPoint { BuildOverride = _ => throw new InvalidOperationException("filter bug") };

        var decision = await Runner(handler, new CapturingDiagnostics()).RunAsync(point, "x", CancellationToken.None);

        Assert.Equal(JevFallbackReasons.FilterError, decision.FallbackReason);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task Run_InterpretThrowsOrReturnsNull_FallsBack()
    {
        var thrown = await Runner(FakeJevHandler.Json(ChoiceResponse(0.9)), new CapturingDiagnostics())
            .RunAsync(new TestPoint { ThrowInInterpret = true }, "x", CancellationToken.None);
        var nulled = await Runner(FakeJevHandler.Json(ChoiceResponse(0.9)), new CapturingDiagnostics())
            .RunAsync(new TestPoint { InterpretNull = true }, "x", CancellationToken.None);

        Assert.Equal(JevFallbackReasons.InterpretError, thrown.FallbackReason);
        Assert.Equal("fallback", thrown.Value);
        Assert.Equal(JevFallbackReasons.NoInterpretation, nulled.FallbackReason);
    }

    [Fact]
    public async Task Run_SameInput_SendsIdenticalRequestBodies()
    {
        var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
        var runner = Runner(handler, new CapturingDiagnostics());

        await runner.RunAsync(new TestPoint(), "  same input  ", CancellationToken.None);
        await runner.RunAsync(new TestPoint(), "  same input  ", CancellationToken.None);

        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(handler.Bodies[0], handler.Bodies[1]);
    }

    [Theory]
    [InlineData(true, "jev-latest", "jev-preview")]
    [InlineData(false, "jev-preview", "jev-preview")]
    [InlineData(false, "", "jev-latest")]
    [InlineData(false, null, "jev-latest")]
    [InlineData(null, null, "jev-latest")]
    public async Task Create_SelectsModelFromPreviewAndModelSettings(bool? preview, string? model, string expected)
    {
        string keyVar = SetTestKey();
        try
        {
            var handler = FakeJevHandler.Json(ChoiceResponse(0.9));
            var settings = new Settings(Jev: new JevSettings(Preview: preview, Model: model, ApiKey: "${" + keyVar + "}",
                Enabled: true));

            var decisions = JevDecisions.Create(settings, null, new HttpClient(handler));
            await decisions.RunAsync(new TestPoint(), "x", CancellationToken.None);

            Assert.True(decisions.IsEnabled);
            using var body = JsonDocument.Parse(handler.Bodies[0]);
            Assert.Equal(expected, body.RootElement.GetProperty("model").GetString());
            Assert.Equal(Key, handler.Requests[0].Headers.Authorization?.Parameter);
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyVar, null);
        }
    }

    [Fact]
    public async Task Run_WritesRealDiagnosticsLineWithAllFieldsAndNoKey()
    {
        string folder = Path.Combine(Path.GetTempPath(), "codeninja_jevlog_" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new DiagnosticsLog(folder, "s1");
            var decisions = new JevDecisions(
                new JevClient(new HttpClient(FakeJevHandler.Json(ChoiceResponse(0.9))), Key, "jev-latest"),
                OptedIn(), log);

            await decisions.RunAsync(new TestPoint(JevPoint.HookAskBrake), "x", CancellationToken.None);

            string line = Assert.Single(File.ReadAllLines(log.FilePath));
            Assert.DoesNotContain(Key, line);
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            Assert.Equal("jev", root.GetProperty("kind").GetString());
            Assert.Equal("hook.askBrake", root.GetProperty("point").GetString());
            Assert.Equal("jev-1.13.0", root.GetProperty("model").GetString());
            Assert.Equal("edit", root.GetProperty("answers").GetProperty("pick").GetProperty("choice").GetString());
            Assert.Equal(0.9, root.GetProperty("confidence").GetDouble());
            Assert.Equal("edit", root.GetProperty("chosen").GetString());
            Assert.False(root.GetProperty("fallbackUsed").GetBoolean());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("fallbackReason").ValueKind);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void JevPoint_NamesAreTheFixedSet()
    {
        Assert.Equal(
            ["search.rerank", "subagent.route", "skill.hint", "hook.askBrake"],
            Enum.GetValues<JevPoint>().Select(p => p.Name()).ToArray());
    }

    [Fact]
    public void DecisionPoint_UndefinedPoint_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TestPoint((JevPoint)42));
    }

    [Fact]
    public void DecisionPoint_DefaultThresholdIsPointSeven()
    {
        Assert.Equal(0.7, new TestPoint().DefaultThreshold);
        Assert.Equal(0.7, new JevDecisions(null, null, null).ThresholdFor(new TestPoint()));
    }
}
