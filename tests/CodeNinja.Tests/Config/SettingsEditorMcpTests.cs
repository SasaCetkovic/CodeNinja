using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Exceptions;

namespace CodeNinja.Tests.Config;

/// <summary>
/// The <c>mcp.servers</c> members of <see cref="SettingsEditor"/> behind <c>codeninja mcp</c> and <c>/mcp</c>:
/// whole-definition adds and removes that the next start loads, never touching <c>.mcp.json</c> or Claude files.
/// Hermetic: the user tier is an XDG override.
/// </summary>
public sealed class SettingsEditorMcpTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-settings-editor-mcp-").FullName;

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "xdg");
    private string UserPath => Path.Combine(Xdg, "codeninja", "settings.json");
    private string LocalPath => Path.Combine(Project, ".codeninja", "settings.local.json");
    private string McpJsonPath => Path.Combine(Project, ".mcp.json");

    public SettingsEditorMcpTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private SettingsEditor Editor => new(Project, Xdg, Home);

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string[] Leftovers(string path) =>
        Directory.Exists(Path.GetDirectoryName(path)!)
            ? Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp")
            : [];

    private static McpServerSettings Http(string url, Dictionary<string, string>? headers = null) =>
        new(Type: "http", Url: url, Headers: headers);

    private Settings Load() => SinkLoggers.UnloggedSettings.Load(Project, xdgConfigHomeOverride: Xdg, userHomeOverride: Home,
        stderr: TextWriter.Null);

    [Fact]
    public void ExposureDefaultsToDirectAndIsNotLive()
    {
        var entry = Assert.Single(Editor.List(), row => row.Key.Name == "mcp.exposure");
        Assert.False(entry.Key.Live);
        Assert.Equal("\"direct\"", entry.Value);
        Editor.Set(SettingsLayer.User, entry.Key.Name, "discovery");
        Editor.AddMcpServer(SettingsLayer.User, "fixture", Http("https://example.invalid/mcp"));
        Assert.Equal("discovery", Load().Mcp!.Exposure);
        Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, entry.Key.Name, "invalid"));
        Assert.Equal("discovery", Load().Mcp!.Exposure);
    }

    [Fact]
    public void AddStdio_WritesCommandArgsAndEnv()
    {
        var stdio = Editor.AddMcpServer(SettingsLayer.Local, "fs", new McpServerSettings(Type: "stdio", Command: "npx",
            Args: ["-y", "@scope/pkg", "/tmp"], Env: new() { ["T"] = "${TOK}" }));
        var http = Editor.AddMcpServer(SettingsLayer.User, "remote",
            Http("https://example.com/mcp", new() { ["Authorization"] = "Bearer ${TOKEN}", ["X-Team"] = "a b" }));

        Assert.Equal(new McpServerChange("fs", LocalPath, null), stdio);
        Assert.Equal(new McpServerChange("remote", UserPath, null), http);
        // The next start loads both servers as written.
        var servers = Load().Mcp!.Servers!;
        var fs = servers["fs"];
        Assert.Equal(("stdio", "npx"), (fs.Type, fs.Command));
        Assert.Equal(["-y", "@scope/pkg", "/tmp"], fs.Args!);
        Assert.Equal("${TOK}", fs.Env!["T"]);
        var remote = servers["remote"];
        Assert.Equal(("http", "https://example.com/mcp"), (remote.Type, remote.Url));
        Assert.Equal(["Authorization", "X-Team"], remote.Headers!.Keys);
        Assert.Equal("Bearer ${TOKEN}", remote.Headers["Authorization"]);
        Assert.Empty(Leftovers(LocalPath));
        Assert.Empty(Leftovers(UserPath));
    }

    [Fact]
    public void Add_NameAlreadyDefinedIgnoringCase_IsRefusedAndTheFileIsUnchanged()
    {
        const string original = """{ "mcp": { "servers": { "BTT": { "url": "http://old" } } } }""";
        Write(UserPath, original);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.AddMcpServer(SettingsLayer.User, "btt", Http("http://new")));

        Assert.Contains(UserPath, ex.Message);
        Assert.Equal(original, File.ReadAllText(UserPath));
        Assert.Empty(Leftovers(UserPath));
    }

    [Fact]
    public void Remove_DropsTheServer_AndEmptyServersAndMcp()
    {
        Write(UserPath, """{ "tools": { "maxIterations": 60 }, "mcp": { "servers": { "btt": { "url": "http://h" } } } }""");

        var change = Editor.RemoveMcpServer(SettingsLayer.User, "btt");

        Assert.Equal(new McpServerChange("btt", UserPath, null), change);
        using var file = JsonDocument.Parse(File.ReadAllText(UserPath));
        Assert.Equal(["tools"], file.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(60, SettingsLoader.LoadAndValidateSettingsFile(UserPath).Tools!.MaxIterations);
    }

    [Fact]
    public void Edits_NeverWriteMcpJsonOrClaudeFiles()
    {
        const string native = """{ "mcpServers": { "btt": { "command": "native" } } }""";
        Write(McpJsonPath, native);

        Editor.AddMcpServer(SettingsLayer.Project, "btt", Http("http://h"));
        Editor.RemoveMcpServer(SettingsLayer.Project, "btt");

        Assert.Equal(native, File.ReadAllText(McpJsonPath));
        Assert.False(Directory.Exists(Path.Combine(Project, ".claude")));
        Assert.False(Directory.Exists(Path.Combine(Home, ".claude")));
    }
}
