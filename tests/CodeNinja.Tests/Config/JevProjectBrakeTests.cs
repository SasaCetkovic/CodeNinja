using System.Text.Json;
using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

/// <summary>
/// Story 9.1: only user settings (and the built-in defaults) can turn Jev or a decision point on or supply the key.
/// Project layers may only turn things off; the keys they may not set are ignored with a warning, a diagnostics record
/// and, for <c>jev.enabled: true</c>, one hint line.
/// </summary>
public sealed class JevProjectBrakeTests : IDisposable
{
    private const string TurnJevOn = "turn Jev on";
    private const string TurnPointOn = "turn a Jev decision point on";
    private const string SetKey = "set the Jev key";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-jev-brake-").FullName;

    public JevProjectBrakeTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(Xdg, "codeninja"));
        Directory.CreateDirectory(Home);
    }

    private string Project => Path.Combine(_root, "project");
    private string Xdg => Path.Combine(_root, "xdg");
    private string Home => Path.Combine(_root, "home");
    private string UserFile => Path.Combine(Xdg, "codeninja", "settings.json");
    private string ProjectFile => Path.Combine(Project, ".codeninja", "settings.json");
    private string LocalFile => Path.Combine(Project, ".codeninja", "settings.local.json");

    private string Hint => $"hint: this project recommends Jev; to turn it on, set \"jev\": {{ \"enabled\": true }} in {UserFile}";

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Sink : IHookDiagnostics
    {
        public List<(string Kind, JsonElement Fields)> Records { get; } = [];

        public void Write(string kind, object fields) =>
            Records.Add((kind, JsonSerializer.SerializeToElement(fields, fields.GetType())));
    }

    private sealed class ThrowingSink : IHookDiagnostics
    {
        public void Write(string kind, object fields) => throw new InvalidOperationException("sink down");
    }

    private sealed class ThrowingWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("stderr closed");
    }

    private sealed record Loaded(Settings Settings, string[] Lines, string Stderr, Sink Sink)
    {
        public JevSettings Jev => Settings.Jev!;

        public string RecordsText => string.Join('\n', Sink.Records.Select(r => r.Kind + " " + r.Fields.GetRawText()));
    }

    private Loaded Load(string? user = null, string? project = null, string? local = null)
    {
        if (user != null) File.WriteAllText(UserFile, user);
        if (project != null) File.WriteAllText(ProjectFile, project);
        if (local != null) File.WriteAllText(LocalFile, local);
        var stderr = new StringWriter();
        var sink = new Sink();
        var settings = SettingsLoader.Load(Project, xdgConfigHomeOverride: Xdg, userHomeOverride: Home, stderr: stderr,
            diagnostics: sink);
        string text = stderr.ToString();
        return new Loaded(settings, text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries), text, sink);
    }

    /// <summary>Loads with one project layer: <c>project</c> (<c>.codeninja/settings.json</c>) or <c>local</c>.</summary>
    private (Loaded Loaded, string File) LoadLayer(string layer, string json, string? user = null) => layer switch
    {
        "project" => (Load(user, project: json), ProjectFile),
        "local" => (Load(user, local: json), LocalFile),
        _ => throw new ArgumentOutOfRangeException(nameof(layer))
    };

    private static string Warning(string key, string file, string action) =>
        $"warning: ignoring '{key}' in '{file}': only user settings can {action}";

    private static void AssertRecord((string Kind, JsonElement Fields) record, string file, string key)
    {
        Assert.Equal("settings-warning", record.Kind);
        Assert.Equal(["file", "key", "reason"], record.Fields.EnumerateObject().Select(p => p.Name));
        Assert.Equal(file, record.Fields.GetProperty("file").GetString());
        Assert.Equal(key, record.Fields.GetProperty("key").GetString());
        Assert.Equal("user-settings-only", record.Fields.GetProperty("reason").GetString());
    }

    private static void AssertNoWarnings(Loaded loaded)
    {
        Assert.Equal(string.Empty, loaded.Stderr);
        Assert.Empty(loaded.Sink.Records);
    }

    private static JevDecisionPointSettings? Point(JevSettings jev, string point) => point switch
    {
        "search.rerank" => jev.Search?.Rerank,
        "subagent.route" => jev.Subagent?.Route,
        "skill.hint" => jev.Skill?.Hint,
        "hook.askBrake" => jev.Hook?.AskBrake,
        _ => throw new ArgumentOutOfRangeException(nameof(point))
    };

    /// <summary>
    /// A settings file whose <c>jev</c> object sets one point's keys, e.g. <c>{ "jev": { "search": { "rerank": { ... } } } }</c>,
    /// after the optional top-level <paramref name="jevKeys"/>.
    /// </summary>
    private static string PointJson(string point, string body, string jevKeys = "")
    {
        string[] parts = point.Split('.');
        return $$"""{ "jev": { {{jevKeys}} "{{parts[0]}}": { "{{parts[1]}}": { {{body}} } } } }""";
    }

    [Fact]
    public void NoLayerOptsIn_JevStaysOff_WithoutWarnings()
    {
        var none = Load();
        Assert.Null(none.Jev.Enabled);
        Assert.Equal("${TYPESAFE_API_KEY}", none.Jev.ApiKey);
        AssertNoWarnings(none);

        // A user file that sets other jev keys leaves jev.enabled unset (normalized by presence).
        var other = Load(user: """{ "jev": { "timeout": 3, "apiKey": "${MY_JEV_KEY}" } }""");
        Assert.Null(other.Jev.Enabled);
        Assert.Equal("${MY_JEV_KEY}", other.Jev.ApiKey);
        AssertNoWarnings(other);
    }

    [Fact]
    public void UserOptIn_TurnsJevOn_WithoutWarnings()
    {
        var loaded = Load(user: """{ "jev": { "enabled": true } }""");

        Assert.True(loaded.Jev.Enabled);
        Assert.Equal("${TYPESAFE_API_KEY}", loaded.Jev.ApiKey);
        AssertNoWarnings(loaded);
    }

    [Fact]
    public void UserLayer_MaySetEveryJevKey_WithoutWarnings()
    {
        var loaded = Load(user: """
            { "jev": { "enabled": true, "apiKey": "${MY_JEV_KEY}",
                       "search": { "rerank": { "enabled": true } }, "subagent": { "route": { "enabled": true } },
                       "skill": { "hint": { "enabled": true } }, "hook": { "askBrake": { "enabled": true } } } }
            """);

        Assert.True(loaded.Jev.Enabled);
        Assert.Equal("${MY_JEV_KEY}", loaded.Jev.ApiKey);
        Assert.All(["search.rerank", "subagent.route", "skill.hint", "hook.askBrake"],
            point => Assert.True(Point(loaded.Jev, point)?.Enabled));
        AssertNoWarnings(loaded);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("project")]
    [InlineData("local")]
    public void OptedIn_OnePointOff_FromAnyLayer(string layer)
    {
        const string optIn = """{ "jev": { "enabled": true } }""";
        const string pointOff = """{ "jev": { "enabled": true, "skill": { "hint": { "enabled": false } } } }""";
        var loaded = layer == "user"
            ? Load(user: pointOff)
            : LoadLayer(layer, """{ "jev": { "skill": { "hint": { "enabled": false } } } }""", user: optIn).Loaded;

        Assert.True(loaded.Jev.Enabled);
        Assert.False(loaded.Jev.Skill?.Hint?.Enabled);
        Assert.Null(loaded.Jev.Search?.Rerank?.Enabled);
        AssertNoWarnings(loaded);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("local")]
    public void ProjectEnablesJev_StaysOff_WarnsWithOneHintAndOneRecord(string layer)
    {
        var (loaded, file) = LoadLayer(layer, """{ "jev": { "enabled": true } }""");

        Assert.Null(loaded.Jev.Enabled);
        Assert.Equal([Warning("jev.enabled", file, TurnJevOn), Hint], loaded.Lines);
        AssertRecord(Assert.Single(loaded.Sink.Records), file, "jev.enabled");
    }

    [Theory]
    [InlineData("project")]
    [InlineData("local")]
    public void ProjectEnablesJev_OverUserFalse_StaysFalse(string layer)
    {
        var (loaded, file) = LoadLayer(layer, """{ "jev": { "enabled": true } }""", user: """{ "jev": { "enabled": false } }""");

        Assert.False(loaded.Jev.Enabled);
        Assert.Equal([Warning("jev.enabled", file, TurnJevOn), Hint], loaded.Lines);
        AssertRecord(Assert.Single(loaded.Sink.Records), file, "jev.enabled");
    }

    [Theory]
    [InlineData("search.rerank", "project")]
    [InlineData("subagent.route", "project")]
    [InlineData("skill.hint", "local")]
    [InlineData("hook.askBrake", "local")]
    public void ProjectEnablesPoint_KeepsLowerValue_ButOtherPointKeysApply(string point, string layer)
    {
        string user = PointJson(point, "\"enabled\": false", jevKeys: "\"enabled\": true,");
        var (loaded, file) = LoadLayer(layer, PointJson(point, "\"enabled\": true, \"threshold\": 0.55"), user);

        Assert.True(loaded.Jev.Enabled);
        Assert.False(Point(loaded.Jev, point)?.Enabled);
        Assert.Equal(0.55, Point(loaded.Jev, point)?.Threshold);
        string key = $"jev.{point}.enabled";
        Assert.Equal([Warning(key, file, TurnPointOn)], loaded.Lines);
        AssertRecord(Assert.Single(loaded.Sink.Records), file, key);
    }

    [Fact]
    public void ProjectEnablesPoint_WithoutLowerValue_LeavesItUnset()
    {
        var loaded = Load(project: """{ "jev": { "search": { "rerank": { "enabled": true } } } }""");

        Assert.Null(loaded.Jev.Search?.Rerank?.Enabled);
        Assert.Equal([Warning("jev.search.rerank.enabled", ProjectFile, TurnPointOn)], loaded.Lines);
        AssertRecord(Assert.Single(loaded.Sink.Records), ProjectFile, "jev.search.rerank.enabled");
    }

    [Theory]
    [InlineData("project", "${CN_SECRET_REDIRECT_VAR}", null)]
    [InlineData("project", "   ", null)]
    [InlineData("local", "sk-literal-project-secret", "${MY_JEV_KEY}")]
    [InlineData("local", "${CN_SECRET_REDIRECT_VAR}", "${MY_JEV_KEY}")]
    public void ProjectSetsKey_IsIgnored_WarnsWithoutShowingTheValue(string layer, string value, string? userKey)
    {
        string user = userKey is null
            ? """{ "jev": { "enabled": true } }"""
            : $$"""{ "jev": { "enabled": true, "apiKey": "{{userKey}}" } }""";
        var (loaded, file) = LoadLayer(layer, $$"""{ "jev": { "apiKey": "{{value}}" } }""", user);

        Assert.True(loaded.Jev.Enabled);
        Assert.Equal(userKey ?? "${TYPESAFE_API_KEY}", loaded.Jev.ApiKey);
        Assert.Equal([Warning("jev.apiKey", file, SetKey)], loaded.Lines);
        AssertRecord(Assert.Single(loaded.Sink.Records), file, "jev.apiKey");
        if (!string.IsNullOrWhiteSpace(value))
        {
            Assert.DoesNotContain(value, loaded.Stderr);
            Assert.DoesNotContain(value, loaded.RecordsText);
        }
    }

    [Theory]
    [InlineData("project", null)]
    [InlineData("local", null)]
    [InlineData("project", "hook.askBrake")]
    [InlineData("local", "subagent.route")]
    public void ProjectDisables_Apply_WithoutWarnings(string layer, string? point)
    {
        string json = point is null ? """{ "jev": { "enabled": false } }""" : PointJson(point, "\"enabled\": false");
        var (loaded, _) = LoadLayer(layer, json, user: """
            { "jev": { "enabled": true, "subagent": { "route": { "enabled": true } }, "hook": { "askBrake": { "enabled": true } } } }
            """);

        if (point is null)
        {
            Assert.False(loaded.Jev.Enabled);
        }
        else
        {
            Assert.True(loaded.Jev.Enabled);
            Assert.False(Point(loaded.Jev, point)?.Enabled);
        }

        AssertNoWarnings(loaded);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("local")]
    public void ProjectV1OptOut_EmptyApiKey_AppliesWithoutWarning(string layer)
    {
        var (loaded, _) = LoadLayer(layer, """{ "jev": { "apiKey": "" } }""",
            user: """{ "jev": { "enabled": true, "apiKey": "${MY_JEV_KEY}" } }""");

        Assert.True(loaded.Jev.Enabled);
        Assert.Equal("", loaded.Jev.ApiKey);
        AssertNoWarnings(loaded);
    }

    [Fact]
    public void ProjectRaisingJev_StillAppliesItsOtherJevKeys()
    {
        var loaded = Load(project: """
            { "jev": { "enabled": true, "timeout": 5, "preview": true, "model": "jev-x",
                       "search": { "rerank": { "threshold": 0.4 } } } }
            """);

        Assert.Null(loaded.Jev.Enabled);
        Assert.Equal(5, loaded.Jev.Timeout);
        Assert.True(loaded.Jev.Preview);
        Assert.Equal("jev-x", loaded.Jev.Model);
        Assert.Equal(0.4, loaded.Jev.Search?.Rerank?.Threshold);
        Assert.Equal([Warning("jev.enabled", ProjectFile, TurnJevOn), Hint], loaded.Lines);
    }

    [Fact]
    public void BothProjectFilesEnableJev_TwoWarnings_OneHint_TwoRecords()
    {
        var loaded = Load(project: """{ "jev": { "enabled": true } }""", local: """{ "jev": { "enabled": true } }""");

        Assert.Null(loaded.Jev.Enabled);
        Assert.Equal(
            [Warning("jev.enabled", ProjectFile, TurnJevOn), Hint, Warning("jev.enabled", LocalFile, TurnJevOn)],
            loaded.Lines);
        Assert.Equal(2, loaded.Sink.Records.Count);
        AssertRecord(loaded.Sink.Records[0], ProjectFile, "jev.enabled");
        AssertRecord(loaded.Sink.Records[1], LocalFile, "jev.enabled");
    }

    [Fact]
    public void EveryIgnoredKey_WarnsInDeterministicOrder_ProjectBeforeLocal()
    {
        // Written in reverse order; warnings follow jev.enabled, jev.apiKey, then the points in JevPoint order.
        const string everything = """
            { "jev": { "hook": { "askBrake": { "enabled": true } }, "skill": { "hint": { "enabled": true } },
                       "subagent": { "route": { "enabled": true } }, "search": { "rerank": { "enabled": true } },
                       "apiKey": "${CN_SECRET_REDIRECT_VAR}", "enabled": true } }
            """;

        var loaded = Load(project: everything, local: everything);

        string[] keys =
        [
            "jev.enabled", "jev.apiKey", "jev.search.rerank.enabled", "jev.subagent.route.enabled",
            "jev.skill.hint.enabled", "jev.hook.askBrake.enabled"
        ];
        string[] actions = [TurnJevOn, SetKey, TurnPointOn, TurnPointOn, TurnPointOn, TurnPointOn];
        string[] Warnings(string file) => keys.Select((key, i) => Warning(key, file, actions[i])).ToArray();
        string[] project = Warnings(ProjectFile);
        Assert.Equal([project[0], Hint, .. project[1..], .. Warnings(LocalFile)], loaded.Lines);

        Assert.Equal(12, loaded.Sink.Records.Count);
        for (int i = 0; i < keys.Length; i++)
        {
            AssertRecord(loaded.Sink.Records[i], ProjectFile, keys[i]);
            AssertRecord(loaded.Sink.Records[keys.Length + i], LocalFile, keys[i]);
        }

        Assert.Null(loaded.Jev.Enabled);
        Assert.Equal("${TYPESAFE_API_KEY}", loaded.Jev.ApiKey);
        Assert.All(["search.rerank", "subagent.route", "skill.hint", "hook.askBrake"],
            point => Assert.Null(Point(loaded.Jev, point)?.Enabled));
        Assert.DoesNotContain("CN_SECRET_REDIRECT_VAR", loaded.Stderr);
        Assert.DoesNotContain("CN_SECRET_REDIRECT_VAR", loaded.RecordsText);
    }

    [Fact]
    public void FailingStderrAndDiagnostics_NeverBreakLoading_AndTheBrakeStillApplies()
    {
        File.WriteAllText(ProjectFile, """{ "jev": { "enabled": true, "apiKey": "${CN_SECRET_REDIRECT_VAR}" } }""");

        var settings = SettingsLoader.Load(Project, xdgConfigHomeOverride: Xdg, userHomeOverride: Home,
            stderr: new ThrowingWriter(), diagnostics: new ThrowingSink());

        Assert.Null(settings.Jev?.Enabled);
        Assert.Equal("${TYPESAFE_API_KEY}", settings.Jev?.ApiKey);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("\"true\"")]
    [InlineData("null")]
    [InlineData("{}")]
    public void Validate_JevEnabledNotBoolean_Throws(string value)
    {
        File.WriteAllText(UserFile, $$"""{ "jev": { "enabled": {{value}} } }""");

        var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(UserFile));

        Assert.Equal("jev.enabled", ex.Key);
        Assert.Equal(UserFile, ex.FilePath);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Validate_JevEnabledBoolean_Loads(string value, bool expected)
    {
        File.WriteAllText(UserFile, $$"""{ "jev": { "Enabled": {{value}} } }""");

        Assert.Equal(expected, SettingsLoader.LoadAndValidateSettingsFile(UserFile).Jev?.Enabled);
    }
}
