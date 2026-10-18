using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests.Config;

/// <summary>
/// The <c>logging</c> settings: <c>logLevel</c> takes the .NET level names ignoring case and an unknown one is a
/// validation error; layers merge <c>logLevel</c> entry by entry; only user settings may set <c>file</c>, which a
/// project layer has ignored with a warning and a <c>settings-warning</c> record; and <c>/config</c> knows both keys, the
/// file for user settings only.
/// </summary>
public sealed class LoggingSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-logging-settings-").FullName;

    public LoggingSettingsTests()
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

    private (Settings Settings, string Stderr, List<(string Kind, JsonObject Fields)> Records) Load(string? user = null, string? project = null, string? local = null)
    {
        if (user != null) File.WriteAllText(UserFile, user);
        if (project != null) File.WriteAllText(ProjectFile, project);
        if (local != null) File.WriteAllText(LocalFile, local);
        var stderr = new StringWriter();
        var sink = new Sink();
        var settings = new SettingsLoader(sink.LoggerFor<SettingsLoader>()).Load(Project, xdgConfigHomeOverride: Xdg, userHomeOverride: Home, stderr: stderr);

        return (settings, stderr.ToString(), sink.Records);
    }

    [Fact]
    public void UserSettings_SetTheFileAndTheLevels()
    {
        var (settings, stderr, records) = Load(user: """{ "logging": { "file": "~/cn.log", "logLevel": { "default": "debug", "CodeNinja.Mcp": "Trace" } } }""");

        Assert.Equal("~/cn.log", settings.Logging!.File);
        Assert.Equal("debug", settings.Logging.LogLevel!["default"]);
        Assert.Equal("Trace", settings.Logging.LogLevel["CodeNinja.Mcp"]);
        Assert.Equal(string.Empty, stderr);
        Assert.Empty(records);
    }

    [Theory]
    [InlineData("\"Loud\"")]
    [InlineData("2")]
    [InlineData("null")]
    public void AnUnknownLevel_IsAValidationError(string level)
    {
        File.WriteAllText(UserFile, $$"""{ "logging": { "logLevel": { "default": {{level}} } } }""");

        var error = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(UserFile));

        Assert.Contains("logging.logLevel.default", error.Message);
        Assert.Contains("'Trace', 'Debug', 'Information', 'Warning', 'Error', 'Critical' or 'None'", error.Message);
    }

    [Fact]
    public void ACategoryWithTwoWildcards_IsAValidationError()
    {
        File.WriteAllText(UserFile, """{ "logging": { "logLevel": { "CodeNinja.*.*": "Debug", "CodeNinja.*Connector": "Debug" } } }""");

        var error = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(UserFile));

        Assert.Contains("logging.logLevel.CodeNinja.*.*", error.Message);
        Assert.Contains("more than one '*'", error.Message);
    }

    [Fact]
    public void AnUnknownLoggingKey_IsAValidationError()
    {
        File.WriteAllText(UserFile, """{ "logging": { "console": true } }""");

        var error = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(UserFile));

        Assert.Contains("logging.console", error.Message);
    }

    [Theory]
    [InlineData("Trace", LogLevel.Trace)]
    [InlineData("information", LogLevel.Information)]
    [InlineData("NONE", LogLevel.None)]
    public void TheLevelNames_ParseIgnoringCase(string text, LogLevel level)
    {
        Assert.True(LoggingSettings.TryParseLevel(text, out var parsed));
        Assert.Equal(level, parsed);
    }

    [Fact]
    public void ProjectLevels_MergeOverTheUsersEntryByEntry_IgnoringCase()
    {
        var (settings, _, _) = Load(
            user: """{ "logging": { "file": "/tmp/cn.log", "logLevel": { "default": "Debug", "CodeNinja.Mcp": "Trace" } } }""",
            project: """{ "logging": { "logLevel": { "DEFAULT": "Warning" } } }""");

        Assert.Equal("/tmp/cn.log", settings.Logging!.File);
        Assert.Equal(2, settings.Logging.LogLevel!.Count);
        Assert.Equal("Warning", settings.Logging.LogLevel["default"]);
        Assert.Equal("Trace", settings.Logging.LogLevel["codeninja.mcp"]);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("local")]
    public void AProjectLogFile_IsIgnored_WithAWarningAndARecord_AndTheUsersApplies(string layer)
    {
        const string json = """{ "logging": { "file": "/tmp/secret-project.log", "logLevel": { "default": "Error" } } }""";
        var user = """{ "logging": { "file": "/tmp/user.log" } }""";
        var (settings, stderr, records) = layer == "project" ? Load(user, project: json) : Load(user, local: json);
        var file = layer == "project" ? ProjectFile : LocalFile;

        Assert.Equal("/tmp/user.log", settings.Logging!.File);
        Assert.Equal("Error", settings.Logging.LogLevel!["default"]);
        var line = Assert.Single(stderr.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal($"warning: ignoring 'logging.file' in '{file}': only user settings can set the log file", line);
        Assert.DoesNotContain("secret-project", stderr);
        var (kind, fields) = Assert.Single(records);
        Assert.Equal("settings-warning", kind);
        Assert.Equal($$"""{"file":{{JsonSerializer.Serialize(file, TestJson.Options)}},"key":"logging.file","reason":"user-settings-only"}""",
            fields.ToJsonString(TestJson.Options));
    }

    [Fact]
    public void TheEditor_SetsTheLogFileInUserSettingsOnly_AndShowsAProjectsAsIgnored()
    {
        var editor = new SettingsEditor(Project, Xdg, Home);

        var refused = Assert.Throws<SettingsEditException>(() => editor.Set(SettingsLayer.Project, "logging.file", "/tmp/cn.log"));
        Assert.Contains("only user settings can set the log file", refused.Message);
        Assert.False(File.Exists(ProjectFile));

        editor.Set(SettingsLayer.User, "logging.file", "/tmp/cn.log");
        editor.Set(SettingsLayer.Project, "logging.logLevel.default", "Warning");
        File.WriteAllText(LocalFile, """{ "logging": { "file": "/tmp/local.log" } }""");

        var layers = editor.Show(SettingsEditor.Require("logging.file"));
        Assert.Equal([(SettingsLayer.User, false), (SettingsLayer.Local, true)], layers.Layers.Select(l => (l.Layer, l.Ignored)));
        Assert.Equal(("\"/tmp/cn.log\"", SettingsLayer.User), (layers.Effective.Value, layers.Effective.Source));
        Assert.Equal("\"Warning\"", editor.Show(SettingsEditor.Require("logging.logLevel.default")).Effective.Value);
        Assert.Throws<SettingsEditException>(() => editor.Set(SettingsLayer.User, "logging.logLevel.default", "Loud"));
    }

    private sealed class Sink : IDiagnosticsSink
    {
        public List<(string Kind, JsonObject Fields)> Records { get; } = [];
        public void Write(string kind, JsonObject fields) => Records.Add((kind, fields));
        public void Write(string kind, IDiagnosticFields fields) => Records.Add((kind, fields.ToJsonObject()));
    }
}
