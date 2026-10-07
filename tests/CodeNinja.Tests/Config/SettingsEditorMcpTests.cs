using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// The <c>mcp.servers</c> members of <see cref="SettingsEditor"/> behind <c>codeninja mcp</c> and <c>/mcp</c>: the
/// effective servers with their sources, and whole-definition adds and removes under the <c>/config</c> file rules.
/// Hermetic: the user tier is an XDG override.
/// </summary>
public sealed class SettingsEditorMcpTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-settings-editor-mcp-").FullName;

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "xdg");
    private string UserPath => Path.Combine(Xdg, "codeninja", "settings.json");
    private string ProjectPath => Path.Combine(Project, ".codeninja", "settings.json");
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

    private Settings Load() => SettingsLoader.Load(Project, xdgConfigHomeOverride: Xdg, userHomeOverride: Home,
        stderr: TextWriter.Null);

    [Fact]
    public void AddHttp_CreatesTheMissingFileAndFolder_AndTheLoaderReadsTheServer()
    {
        var change = Editor.AddMcpServer(SettingsLayer.User, "btt", Http("http://127.0.0.1:64832/mcp"));

        Assert.Equal(new McpServerChange("btt", UserPath, null), change);
        Assert.Equal("""
            {
              "mcp": {
                "servers": {
                  "btt": {
                    "type": "http",
                    "url": "http://127.0.0.1:64832/mcp"
                  }
                }
              }
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(UserPath));
        var server = Load().Mcp!.Servers!["btt"];
        Assert.Equal(("http", "http://127.0.0.1:64832/mcp"), (server.Type, server.Url));
        Assert.Empty(Leftovers(UserPath));
    }

    [Fact]
    public void AddHttpWithHeaders_WritesThemInOrder()
    {
        Editor.AddMcpServer(SettingsLayer.Project, "remote",
            Http("https://example.com/mcp", new() { ["Authorization"] = "Bearer ${TOKEN}", ["X-Team"] = "a b" }));

        Assert.Equal("""
            {
              "mcp": {
                "servers": {
                  "remote": {
                    "type": "http",
                    "url": "https://example.com/mcp",
                    "headers": {
                      "Authorization": "Bearer ${TOKEN}",
                      "X-Team": "a b"
                    }
                  }
                }
              }
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(ProjectPath));
    }

    [Fact]
    public void AddStdio_WritesCommandArgsAndEnv()
    {
        Editor.AddMcpServer(SettingsLayer.Local, "fs", new McpServerSettings(Type: "stdio", Command: "npx",
            Args: ["-y", "@scope/pkg", "/tmp"], Env: new() { ["T"] = "${TOK}" }));

        Assert.Equal("""
            {
              "mcp": {
                "servers": {
                  "fs": {
                    "type": "stdio",
                    "command": "npx",
                    "args": [
                      "-y",
                      "@scope/pkg",
                      "/tmp"
                    ],
                    "env": {
                      "T": "${TOK}"
                    }
                  }
                }
              }
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(LocalPath));
        var server = Load().Mcp!.Servers!["fs"];
        Assert.Equal(["-y", "@scope/pkg", "/tmp"], server.Args!);
        Assert.Equal("${TOK}", server.Env!["T"]);
    }

    [Fact]
    public void AddStdioWithoutArgsOrEnv_WritesOnlyTypeAndCommand()
    {
        Editor.AddMcpServer(SettingsLayer.User, "one", new McpServerSettings(Type: "stdio", Command: "server", Args: [],
            Env: []));

        Assert.Contains("\"one\": {\n        \"type\": \"stdio\",\n        \"command\": \"server\"\n      }",
            File.ReadAllText(UserPath));
    }

    [Fact]
    public void Add_KeepsOtherKeys_AndUsesMixedCaseMcpAndServersKeys()
    {
        Write(UserPath, """{ "tools": { "maxIterations": 60 }, "MCP": { "connectTimeout": 5, "Servers": { "old": { "command": "x" } } } }""");

        Editor.AddMcpServer(SettingsLayer.User, "btt", Http("http://h/mcp"));

        string text = File.ReadAllText(UserPath);
        Assert.DoesNotContain("\"mcp\"", text);
        Assert.DoesNotContain("\"servers\"", text);
        var settings = SettingsLoader.LoadAndValidateSettingsFile(UserPath);
        Assert.Equal(60, settings.Tools!.MaxIterations);
        Assert.Equal(5, settings.Mcp!.ConnectTimeout);
        Assert.Equal(["old", "btt"], settings.Mcp.Servers!.Keys);
        Assert.EndsWith("}\n", text);
    }

    [Fact]
    public void Add_NameAlreadyDefinedIgnoringCase_IsRefusedAndTheFileIsUnchanged()
    {
        const string original = """{ "mcp": { "servers": { "BTT": { "url": "http://old" } } } }""";
        Write(UserPath, original);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.AddMcpServer(SettingsLayer.User, "btt", Http("http://new")));

        Assert.Equal($"cannot add btt: already defined in {UserPath}; remove it first", ex.Message);
        Assert.Equal(original, File.ReadAllText(UserPath));
        Assert.Empty(Leftovers(UserPath));
    }

    [Fact]
    public void Add_ToAnInvalidTarget_IsRefusedAndTheFileIsUnchanged()
    {
        const string original = """{ "unknownKey": 1 }""";
        Write(ProjectPath, original);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.AddMcpServer(SettingsLayer.Project, "btt", Http("http://h")));

        Assert.StartsWith($"cannot add btt: Error in settings file '{ProjectPath}'", ex.Message);
        Assert.Equal(original, File.ReadAllText(ProjectPath));
    }

    [Fact]
    public void Add_KeepsTheTargetsFileMode()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Write(UserPath, "{}");
        File.SetUnixFileMode(UserPath, mode);

        Editor.AddMcpServer(SettingsLayer.User, "btt", Http("http://h"));

        Assert.Equal(mode, File.GetUnixFileMode(UserPath));
    }

    [Fact]
    public void Add_ShadowedByAHigherLayer_NamesThatFile()
    {
        Write(LocalPath, """{ "mcp": { "servers": { "Btt": { "url": "http://local" } } } }""");

        var change = Editor.AddMcpServer(SettingsLayer.User, "btt", Http("http://user"));

        Assert.Equal(LocalPath, change.OverriddenBy);
        Assert.Null(Editor.AddMcpServer(SettingsLayer.Local, "other", Http("http://h")).OverriddenBy);
        // An add names only a layer above the target: the user's low lies below the project file.
        Editor.AddMcpServer(SettingsLayer.User, "low", Http("http://user"));
        Assert.Null(Editor.AddMcpServer(SettingsLayer.Project, "low", Http("http://project")).OverriddenBy);
    }

    [Fact]
    public void Add_ShadowedByMcpJson_NamesIt_EvenOverAHigherLayer()
    {
        Write(ProjectPath, """{ "mcp": { "servers": { "btt": { "url": "http://project" } } } }""");
        Write(McpJsonPath, """{ "mcpServers": { "BTT": { "command": "native" } } }""");

        var change = Editor.AddMcpServer(SettingsLayer.User, "btt", Http("http://user"));

        Assert.Equal(McpJsonPath, change.OverriddenBy);
        Assert.Null(change.SkippedBy);
    }

    [Fact]
    public void Add_ANameMcpJsonSkips_NamesItAsSkipping_NotAsApplying()
    {
        Write(LocalPath, """{ "mcp": { "servers": { "sk": { "url": "http://local" } } } }""");
        Write(McpJsonPath, """{ "mcpServers": { "sk": { "command": "x", "otherTool": true } } }""");

        var change = Editor.AddMcpServer(SettingsLayer.User, "SK", Http("http://s/mcp"));

        Assert.Equal(new McpServerChange("SK", UserPath, OverriddenBy: null, SkippedBy: McpJsonPath), change);
        Assert.Empty(Editor.McpServers());
    }

    [Fact]
    public void Remove_DropsTheServer_AndEmptyServersAndMcp()
    {
        Write(UserPath, """{ "tools": { "maxIterations": 60 }, "mcp": { "servers": { "btt": { "url": "http://h" } } } }""");

        var change = Editor.RemoveMcpServer(SettingsLayer.User, "btt");

        Assert.Equal(new McpServerChange("btt", UserPath, null), change);
        Assert.Equal("{\n  \"tools\": {\n    \"maxIterations\": 60\n  }\n}\n", File.ReadAllText(UserPath));
    }

    [Fact]
    public void Remove_MatchesIgnoringCase_AndKeepsMcpWithOtherKeys()
    {
        Write(LocalPath, """{ "Mcp": { "connectTimeout": 5, "SERVERS": { "BTT": { "url": "http://h" } } } }""");

        Editor.RemoveMcpServer(SettingsLayer.Local, "btt");

        Assert.Equal("{\n  \"Mcp\": {\n    \"connectTimeout\": 5\n  }\n}\n", File.ReadAllText(LocalPath));
    }

    [Fact]
    public void Remove_KeepsOtherServers()
    {
        Write(UserPath, """{ "mcp": { "servers": { "a": { "url": "http://a" }, "b": { "url": "http://b" } } } }""");

        Editor.RemoveMcpServer(SettingsLayer.User, "a");

        Assert.Equal(["b"], SettingsLoader.LoadAndValidateSettingsFile(UserPath).Mcp!.Servers!.Keys);
    }

    [Fact]
    public void Remove_NotInTheTarget_NamesEachOtherFileThatDefinesIt()
    {
        Write(UserPath, """{ "mcp": { "servers": { "other": { "url": "http://h" } } } }""");
        Write(ProjectPath, """{ "mcp": { "servers": { "BTT": { "url": "http://h" } } } }""");
        Write(LocalPath, "{}");
        Write(McpJsonPath, """{ "mcpServers": { "btt": { "command": "native" } } }""");
        string original = File.ReadAllText(UserPath);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.RemoveMcpServer(SettingsLayer.User, "btt"));

        Assert.Equal($"cannot remove btt: not defined in {UserPath}; defined in {ProjectPath}; defined in {McpJsonPath}",
            ex.Message);
        Assert.Equal(original, File.ReadAllText(UserPath));
    }

    [Fact]
    public void Remove_NotInTheTarget_StillNamesAMcpJsonThatSkipsTheName()
    {
        Write(McpJsonPath, """{ "mcpServers": { "sk": { "command": "x", "otherTool": true } } }""");

        var ex = Assert.Throws<SettingsEditException>(() => Editor.RemoveMcpServer(SettingsLayer.User, "sk"));

        Assert.Equal($"cannot remove sk: not defined in {UserPath}; defined in {McpJsonPath}", ex.Message);
    }

    [Fact]
    public void Remove_WhileALowerLayerStillDefinesTheName_NamesThatFile()
    {
        Write(UserPath, """{ "mcp": { "servers": { "both": { "url": "http://u/mcp" } } } }""");
        Write(ProjectPath, """{ "mcp": { "servers": { "both": { "url": "http://p/mcp" } } } }""");
        Write(LocalPath, """{ "mcp": { "servers": { "local": { "url": "http://l/mcp" } } } }""");

        var change = Editor.RemoveMcpServer(SettingsLayer.Project, "both");

        Assert.Equal(new McpServerChange("both", ProjectPath, UserPath), change);
        Assert.Equal("http://u/mcp", Editor.McpServers().Single(s => s.Name == "both").Definition.Url);
    }

    [Fact]
    public void Remove_WhenMcpJsonSkipsTheName_SaysSo()
    {
        Write(UserPath, """{ "mcp": { "servers": { "sk": { "url": "http://u/mcp" } } } }""");
        Write(ProjectPath, """{ "mcp": { "servers": { "sk": { "url": "http://p/mcp" } } } }""");
        Write(McpJsonPath, """{ "mcpServers": { "sk": { "command": "x", "otherTool": true } } }""");

        var change = Editor.RemoveMcpServer(SettingsLayer.Project, "sk");

        Assert.Equal(new McpServerChange("sk", ProjectPath, OverriddenBy: null, SkippedBy: McpJsonPath), change);
    }

    [Fact]
    public void Remove_FromAMissingFile_IsNotDefinedAndCreatesNothing()
    {
        var ex = Assert.Throws<SettingsEditException>(() => Editor.RemoveMcpServer(SettingsLayer.Local, "btt"));

        Assert.Equal($"cannot remove btt: not defined in {LocalPath}", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(Project, ".codeninja")));
    }

    [Fact]
    public void Remove_ShadowedByAHigherLayer_NamesThatFile()
    {
        Write(UserPath, """{ "mcp": { "servers": { "btt": { "url": "http://user" } } } }""");
        Write(ProjectPath, """{ "mcp": { "servers": { "btt": { "url": "http://project" } } } }""");

        Assert.Equal(ProjectPath, Editor.RemoveMcpServer(SettingsLayer.User, "btt").OverriddenBy);
    }

    [Fact]
    public void McpServers_WithoutFiles_IsEmpty()
    {
        Assert.Empty(Editor.McpServers());
    }

    [Fact]
    public void McpServers_ListsTheEffectiveServersSortedByName_WithTheirSource()
    {
        Write(UserPath, """{ "mcp": { "servers": { "zeta": { "url": "http://user" }, "Shared": { "url": "http://user" } } } }""");
        Write(ProjectPath, """{ "mcp": { "servers": { "SHARED": { "url": "http://project" }, "alpha": { "command": "a" } } } }""");
        Write(LocalPath, """{ "mcp": { "servers": { "mid": { "type": "stdio", "command": "m" } } } }""");
        Write(McpJsonPath, """{ "mcpServers": { "Zeta": { "command": "native" }, "native": { "command": "n" } } }""");

        var servers = Editor.McpServers();

        Assert.Equal(
        [
            ("alpha", "project"), ("mid", "local"), ("native", ".mcp.json"), ("Shared", "project"), ("zeta", ".mcp.json")
        ], servers.Select(s => (s.Name, s.Source)));
        Assert.Equal("http://project", servers.Single(s => s.Name == "Shared").Definition.Url);
        Assert.Equal("native", servers.Single(s => s.Name == "zeta").Definition.Command);
        // The same servers, spelling included, as the next start loads them.
        Assert.Equal(Load().Mcp!.Servers!.Keys.Order(StringComparer.Ordinal),
            servers.Select(s => s.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void McpServers_AMcpJsonServerSkippedForAnUnknownKey_HidesTheLowerDefinition_AndWarns()
    {
        Write(UserPath, """{ "mcp": { "servers": { "btt": { "url": "http://user" } } } }""");
        Write(McpJsonPath, """{ "mcpServers": { "btt": { "command": "x", "otherTool": true } } }""");
        using var warnings = new StringWriter();

        Assert.Empty(Editor.McpServers(warnings));
        Assert.Equal($"warning: MCP server 'btt' in '{McpJsonPath}' has unknown key 'otherTool'; continuing without it\n",
            warnings.ToString().ReplaceLineEndings("\n"));
        Assert.Empty(Editor.McpServers());
    }

    [Fact]
    public void McpServers_AnInvalidFile_ThrowsTheLoaderMessage()
    {
        Write(ProjectPath, """{ "mcp": { "servers": { "a": { "bogus": 1 } } } }""");

        var ex = Assert.Throws<SettingsEditException>(() => Editor.McpServers());

        Assert.StartsWith($"Error in settings file '{ProjectPath}'", ex.Message);
    }

    [Fact]
    public void McpServers_AnInvalidMcpJson_ThrowsTheLoaderMessage()
    {
        Write(McpJsonPath, "{ not json");

        var ex = Assert.Throws<SettingsEditException>(() => Editor.McpServers());

        Assert.StartsWith($"Error in settings file '{McpJsonPath}'", ex.Message);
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
