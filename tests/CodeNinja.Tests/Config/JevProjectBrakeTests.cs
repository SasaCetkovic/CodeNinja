using System.Text.Json;
using System.Text.Json.Nodes;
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

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Sink : IDiagnosticsSink
    {
        public List<(string Kind, JsonElement Fields)> Records { get; } = [];

        public void Write(string kind, JsonObject fields) =>
            Records.Add((kind, JsonSerializer.SerializeToElement(fields, fields.GetType(), TestJson.Options)));

        public void Write(string kind, IDiagnosticFields fields) => Write(kind, fields.ToJsonObject());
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
        var settings = new SettingsLoader(sink.LoggerFor<SettingsLoader>()).Load(Project, xdgConfigHomeOverride: Xdg, userHomeOverride: Home, stderr: stderr);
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

    private static void AssertWarning(string line, string file, string key)
    {
        Assert.Contains($"'{key}'", line);
        Assert.Contains(file, line);
    }

    private static void AssertRecord((string Kind, JsonElement Fields) record, string file, string key)
    {
        Assert.Equal("settings-warning", record.Kind);
        Assert.Equal(["file", "key", "reason"], record.Fields.EnumerateObject().Select(p => p.Name));
        Assert.Equal(file, record.Fields.GetProperty("file").GetString());
        Assert.Equal(key, record.Fields.GetProperty("key").GetString());
        Assert.Equal("user-settings-only", record.Fields.GetProperty("reason").GetString());
    }

    [Fact]
    public void UserOptIn_TurnsJevOn_WithoutWarnings()
    {
        var loaded = Load(user: """{ "jev": { "enabled": true } }""");

        Assert.True(loaded.Jev.Enabled);
        Assert.Equal("${TYPESAFE_API_KEY}", loaded.Jev.ApiKey);
        Assert.Equal(string.Empty, loaded.Stderr);
        Assert.Empty(loaded.Sink.Records);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("local")]
    public void ProjectEnablesJev_StaysOff_WarnsWithOneHintAndOneRecord(string layer)
    {
        var (loaded, file) = LoadLayer(layer, """{ "jev": { "enabled": true } }""");

        Assert.Null(loaded.Jev.Enabled);
        Assert.Equal(2, loaded.Lines.Length);
        AssertWarning(loaded.Lines[0], file, "jev.enabled");
        // The hint names the user file, the one place that can turn Jev on.
        Assert.Contains(UserFile, loaded.Lines[1]);
        AssertRecord(Assert.Single(loaded.Sink.Records), file, "jev.enabled");
    }

    private static JevDecisionPointSettings? Point(JevSettings jev, string point) => point switch
    {
        "search.rerank" => jev.Search?.Rerank,
        "subagent.route" => jev.Subagent?.Route,
        "skill.hint" => jev.Skill?.Hint,
        "hook.askBrake" => jev.Hook?.AskBrake,
        "claude.dialog" => jev.Claude?.Dialog,
        "agy.dialog" => jev.Agy?.Dialog,
        "input.escalate" => jev.Input?.Escalate,
        "input.reply" => jev.Input?.Reply,
        _ => throw new ArgumentOutOfRangeException(nameof(point))
    };

    /// <summary>A settings file whose <c>jev</c> object sets one point's keys, after the optional top-level ones.</summary>
    private static string PointJson(string point, string body, string jevKeys = "")
    {
        string[] parts = point.Split('.');
        return $$"""{ "jev": { {{jevKeys}} "{{parts[0]}}": { "{{parts[1]}}": { {{body}} } } } }""";
    }

    [Theory]
    [InlineData("search.rerank", "project")]
    [InlineData("search.rerank", "local")]
    [InlineData("subagent.route", "project")]
    [InlineData("subagent.route", "local")]
    [InlineData("skill.hint", "project")]
    [InlineData("skill.hint", "local")]
    [InlineData("hook.askBrake", "project")]
    [InlineData("hook.askBrake", "local")]
    [InlineData("claude.dialog", "project")]
    [InlineData("claude.dialog", "local")]
    [InlineData("agy.dialog", "project")]
    [InlineData("agy.dialog", "local")]
    [InlineData("input.escalate", "project")]
    [InlineData("input.escalate", "local")]
    [InlineData("input.reply", "project")]
    [InlineData("input.reply", "local")]
    public void ProjectEnablesPoint_KeepsTheUsersFalse_WarnsNamingThePoint(string point, string layer)
    {
        string user = PointJson(point, "\"enabled\": false", jevKeys: "\"enabled\": true,");
        var (loaded, file) = LoadLayer(layer, PointJson(point, "\"enabled\": true"), user);

        Assert.True(loaded.Jev.Enabled);
        Assert.False(Point(loaded.Jev, point)?.Enabled);
        string key = $"jev.{point}.enabled";
        AssertWarning(Assert.Single(loaded.Lines), file, key);
        AssertRecord(Assert.Single(loaded.Sink.Records), file, key);
    }

    // The same project file may still turn Jev or a point off: that applies without a warning of its own.
    [Theory]
    [InlineData("project", "${CN_SECRET_REDIRECT_VAR}", null, null)]
    [InlineData("project", "   ", null, "jev")]
    [InlineData("local", "sk-literal-project-secret", "${MY_JEV_KEY}", "hook.askBrake")]
    [InlineData("local", "${CN_SECRET_REDIRECT_VAR}", "${MY_JEV_KEY}", "jev")]
    public void ProjectSetsKey_IsIgnored_WarnsWithoutShowingTheValue(string layer, string value, string? userKey,
        string? turnedOff)
    {
        string user = userKey is null
            ? """{ "jev": { "enabled": true, "hook": { "askBrake": { "enabled": true } } } }"""
            : $$"""{ "jev": { "enabled": true, "apiKey": "{{userKey}}", "hook": { "askBrake": { "enabled": true } } } }""";
        string off = turnedOff switch
        {
            "jev" => """, "enabled": false""",
            "hook.askBrake" => """, "hook": { "askBrake": { "enabled": false } }""",
            _ => ""
        };
        var (loaded, file) = LoadLayer(layer, $$"""{ "jev": { "apiKey": "{{value}}"{{off}} } }""", user);

        Assert.Equal(turnedOff != "jev", loaded.Jev.Enabled);
        Assert.Equal(turnedOff != "hook.askBrake", loaded.Jev.Hook?.AskBrake?.Enabled);
        Assert.Equal(userKey ?? "${TYPESAFE_API_KEY}", loaded.Jev.ApiKey);
        AssertWarning(Assert.Single(loaded.Lines), file, "jev.apiKey");
        AssertRecord(Assert.Single(loaded.Sink.Records), file, "jev.apiKey");
        if (!string.IsNullOrWhiteSpace(value))
        {
            Assert.DoesNotContain(value, loaded.Stderr);
            Assert.DoesNotContain(value, loaded.RecordsText);
        }
    }
}
