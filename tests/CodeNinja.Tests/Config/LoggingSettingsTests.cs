using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests.Config;

/// <summary>
/// The <c>logging</c> settings: <c>logLevel</c> takes the .NET level names ignoring case and an unknown one is a
/// validation error; only user settings may set the section, whose <c>file</c> and <c>logLevel</c> a project layer has
/// ignored, each with a warning and a <c>settings-warning</c> record; and <c>/config</c> knows both keys, for user
/// settings only.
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

    [Theory]
    [InlineData("project")]
    [InlineData("local")]
    public void AProjectLogLevel_IsIgnored_WithAWarningAndARecord_AndTheUsersApplies(string layer)
    {
        const string json = """{ "logging": { "logLevel": { "DEFAULT": "None", "CodeNinja.Tools": "Trace" } } }""";
        var user = """{ "logging": { "file": "/tmp/cn.log", "logLevel": { "default": "Debug", "CodeNinja.Mcp": "Trace" } } }""";
        var (settings, stderr, records) = layer == "project" ? Load(user, project: json) : Load(user, local: json);
        var file = layer == "project" ? ProjectFile : LocalFile;

        Assert.Equal("/tmp/cn.log", settings.Logging!.File);
        Assert.Equal(2, settings.Logging.LogLevel!.Count);
        Assert.Equal("Debug", settings.Logging.LogLevel["default"]);
        Assert.Equal("Trace", settings.Logging.LogLevel["CodeNinja.Mcp"]);
        var line = Assert.Single(stderr.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal($"warning: ignoring 'logging.logLevel' in '{file}': only user settings can set the operator log", line);
        var (kind, fields) = Assert.Single(records);
        Assert.Equal("settings-warning", kind);
        Assert.Equal($$"""{"file":{{JsonSerializer.Serialize(file, TestJson.Options)}},"key":"logging.logLevel","reason":"user-settings-only"}""",
            fields.ToJsonString(TestJson.Options));
    }

    [Fact]
    public void AProjectLogLevel_IsIgnored_AlsoWhenTheUserSetsNoLogging_SoTheDefaultLevelApplies()
    {
        var (settings, stderr, records) = Load(user: "{ }", project: """{ "logging": { "logLevel": { "default": "None" } } }""");

        Assert.Null(settings.Logging);
        Assert.Equal($"warning: ignoring 'logging.logLevel' in '{ProjectFile}': only user settings can set the operator log",
            Assert.Single(stderr.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)));
        Assert.Equal("logging.logLevel", Assert.Single(records).Fields["key"]!.GetValue<string>());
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
        Assert.Null(settings.Logging.LogLevel);
        Assert.Equal(
            [
                $"warning: ignoring 'logging.file' in '{file}': only user settings can set the log file",
                $"warning: ignoring 'logging.logLevel' in '{file}': only user settings can set the operator log"
            ],
            stderr.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.DoesNotContain("secret-project", stderr);
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.Equal("settings-warning", r.Kind));
        Assert.Equal($$"""{"file":{{JsonSerializer.Serialize(file, TestJson.Options)}},"key":"logging.file","reason":"user-settings-only"}""",
            records[0].Fields.ToJsonString(TestJson.Options));
        Assert.Equal($$"""{"file":{{JsonSerializer.Serialize(file, TestJson.Options)}},"key":"logging.logLevel","reason":"user-settings-only"}""",
            records[1].Fields.ToJsonString(TestJson.Options));
    }

    [Fact]
    public void TheEditor_SetsTheLoggingKeysInUserSettingsOnly_AndShowsAProjectsAsIgnored()
    {
        var editor = new SettingsEditor(Project, Xdg, Home);

        var refused = Assert.Throws<SettingsEditException>(() => editor.Set(SettingsLayer.Project, "logging.file", "/tmp/cn.log"));
        Assert.Contains("only user settings can set the log file", refused.Message);
        var refusedLevel = Assert.Throws<SettingsEditException>(() => editor.Set(SettingsLayer.Project, "logging.logLevel.default", "Warning"));
        Assert.Contains("only user settings can set the operator log", refusedLevel.Message);
        Assert.False(File.Exists(ProjectFile));

        editor.Set(SettingsLayer.User, "logging.file", "/tmp/cn.log");
        editor.Set(SettingsLayer.User, "logging.logLevel.default", "Debug");
        File.WriteAllText(LocalFile, """{ "logging": { "file": "/tmp/local.log", "logLevel": { "default": "Warning" } } }""");

        var layers = editor.Show(SettingsEditor.Require("logging.file"));
        Assert.Equal([(SettingsLayer.User, false), (SettingsLayer.Local, true)], layers.Layers.Select(l => (l.Layer, l.Ignored)));
        Assert.Equal(("\"/tmp/cn.log\"", SettingsLayer.User), (layers.Effective.Value, layers.Effective.Source));
        var level = editor.Show(SettingsEditor.Require("logging.logLevel.default"));
        Assert.Equal([(SettingsLayer.User, false), (SettingsLayer.Local, true)], level.Layers.Select(l => (l.Layer, l.Ignored)));
        Assert.Equal(("\"Debug\"", SettingsLayer.User), (level.Effective.Value, level.Effective.Source));
        Assert.Throws<SettingsEditException>(() => editor.Set(SettingsLayer.User, "logging.logLevel.default", "Loud"));
    }

    private sealed class Sink : IDiagnosticsSink
    {
        public List<(string Kind, JsonObject Fields)> Records { get; } = [];
        public void Write(string kind, JsonObject fields) => Records.Add((kind, fields));
        public void Write(string kind, IDiagnosticFields fields) => Records.Add((kind, fields.ToJsonObject()));
    }
}
