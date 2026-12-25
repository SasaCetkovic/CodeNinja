using CodeNinja.Config;
using CodeNinja.Exceptions;

namespace CodeNinja.Tests.Config;

public sealed class JsoncSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-jsonc-").FullName;

    private string Xdg => Path.Combine(_root, "xdg");
    private string Home => Path.Combine(_root, "home");
    private string Project => Path.Combine(_root, "project");
    private string UserPath => Path.Combine(Xdg, "codeninja", "settings.jsonc");
    private string ProjectPath => Path.Combine(Project, ".codeninja", "settings.jsonc");
    private string LocalPath => Path.Combine(Project, ".codeninja", "settings.local.jsonc");
    private SettingsEditor Editor => new(Project, Xdg, Home);

    public JsoncSettingsTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(ProjectPath)!);
        Directory.CreateDirectory(Home);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Settings Load(TextWriter? stderr = null) => SinkLoggers.UnloggedSettings.Load(Project, null, Xdg, Home, stderr ?? TextWriter.Null);

    [Theory]
    [InlineData("json")]
    [InlineData("jsonc")]
    public void Config_LeavesCommentsAndQuotedMarkersIntactInEitherExtension(string extension)
    {
        string path = Path.ChangeExtension(UserPath, extension);
        File.WriteAllText(path, """
            // My profiles
            {
              "profiles": [ /* keep this one */
                { "name": "Démo \"//\" /*literal*/", "type": "main", "provider": "mine", "model": "m" }
              ],
              "providers": { "mine": { "endpoint": "https://example.org/v1?a=1&b=2" } }
            }
            """);

        const string name = "Démo \"//\" /*literal*/";
        Assert.Equal(name, Assert.Single(Load().Profiles!).Name);
        const string key = "tools.maxIterations";
        Assert.Equal(path, Editor.Set(SettingsLayer.User, key, "5").Path);
        Assert.Equal(5, Load().Tools!.MaxIterations);
        Editor.Set(SettingsLayer.User, key, "7");
        Assert.Equal(7, Load().Tools!.MaxIterations);
        Assert.Equal(path, Editor.Unset(SettingsLayer.User, key).Path);

        var file = SettingsLoader.LoadSettingsFile(path);
        Assert.Null(file.Settings.Tools);
        Assert.Equal(name, Assert.Single(file.Settings.Profiles!).Name);
        Assert.Equal("https://example.org/v1?a=1&b=2", file.Settings.Providers!["mine"].Endpoint);
        Assert.Contains("// My profiles", file.Text);
        Assert.Contains("/* keep this one */", file.Text);
    }

    [Fact]
    public void Set_NormalizesRepeatedKeysAndPreservesCommentsAroundTheValue()
    {
        File.WriteAllText(ProjectPath, """
            { "tools": {
              "maxIterations": 1,
              /* 日本語, */ "timeoutSeconds": 5,
              "MAXITERATIONS": /* keep */ 3 // last wins
            } }
            """);

        Editor.Set(SettingsLayer.Project, "tools.maxIterations", "12");
        var file = SettingsLoader.LoadSettingsFile(ProjectPath);
        Assert.Equal(12, file.Settings.Tools!.MaxIterations);
        Assert.Equal(5, file.Settings.Tools.TimeoutSeconds);
        Assert.Contains("/* 日本語, */", file.Text);
        Assert.Contains("\"maxIterations\": /* keep */ 12 // last wins", file.Text);
        Assert.DoesNotContain("MAXITERATIONS", file.Text);
        Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.Project, "effort", "null"));
        Assert.Equal(file.Text, File.ReadAllText(ProjectPath));
    }

    [Fact]
    public void Load_AndConfigShow_ChooseJsoncInsteadOfMergingSiblingsAtEveryLayer()
    {
        foreach (string path in new[] { UserPath, ProjectPath, LocalPath })
        {
            File.WriteAllText(Path.ChangeExtension(path, "json"), """{ "tools": { "maxRepairs": 9 } }""");
        }
        File.WriteAllText(UserPath, """{ "tools": { "maxIterations": 1 }, "tmux": { "enabled": true } }""");
        File.WriteAllText(ProjectPath, """{ "tools": { "maxIterations": 2 }, "lsp": { "timeout": 15 } }""");
        File.WriteAllText(LocalPath, """{ "tools": { "maxIterations": 3 } }""");

        var settings = Load();
        Assert.True(settings.Tmux!.Enabled);
        Assert.Equal(15, settings.Lsp!.Timeout);
        Assert.Equal(3, settings.Tools!.MaxIterations);
        Assert.Null(settings.Tools.MaxRepairs);
        var shown = Editor.Show(SettingsEditor.Require("tools.maxIterations"));
        Assert.Equal([UserPath, ProjectPath, LocalPath], shown.Layers.Select(layer => layer.Path));
        Assert.Equal(SettingsLayer.Local, shown.Effective.Source);

        var change = Editor.Set(SettingsLayer.Project, "tools.maxIterations", "4");
        Assert.Equal((ProjectPath, LocalPath), (change.Path, change.OverriddenBy));
    }

    [Fact]
    public void Seed_ExistingJsoncPreventsCreatingJson()
    {
        const string original = "{ /* custom */ }";
        File.WriteAllText(UserPath, original);

        Assert.False(UserSettingsFile.Seed(TextWriter.Null, Xdg, Home));
        Assert.False(File.Exists(Path.ChangeExtension(UserPath, "json")));
        Assert.Equal(original, File.ReadAllText(UserPath));
    }

    [Fact]
    public void Unset_FirstAndLastMembers_UsesTheSeparatorsNotCommasInComments()
    {
        File.WriteAllText(ProjectPath, """
            { "Context": {
              "warnPercent": 50 /* not a , separator */, // keep the next, please
              "maxHandoffs": 2 /* keep, too */, // another ,
              "handoffPercent": 90
            } }
            """);

        Assert.Equal(ProjectPath, Editor.Unset(SettingsLayer.Project, "context.warnPercent").Path);
        Assert.Equal(ProjectPath, Editor.Unset(SettingsLayer.Project, "context.handoffPercent").Path);

        var file = SettingsLoader.LoadSettingsFile(ProjectPath);
        Assert.Equal(new ContextSettings(MaxHandoffs: 2), file.Settings.Context);
        Assert.Contains("// keep the next, please", file.Text);
        Assert.Contains("/* keep, too */", file.Text);
    }

    [Fact]
    public void Mcp_AddAndRemove_UseLocalJsoncAndLeaveTheOtherServerAndJsonAlone()
    {
        string sibling = Path.ChangeExtension(LocalPath, "json");
        File.WriteAllText(sibling, "{}");
        File.WriteAllText(LocalPath, """
            { "mcp": { "servers": {
              "MyServer": { "url": "https://example.org/mcp" } // leave this, too
            } } }
            """);

        var added = Editor.AddMcpServer(SettingsLayer.Local, "extra", new McpServerSettings(Command: "run"));
        Assert.Equal(LocalPath, added.Path);
        Assert.Equal("run", Load().Mcp!.Servers!["extra"].Command);
        Assert.Equal(LocalPath, Editor.RemoveMcpServer(SettingsLayer.Local, "EXTRA").Path);

        var server = Assert.Single(Editor.McpServers());
        Assert.Equal(("MyServer", "https://example.org/mcp"), (server.Name, server.Definition.Url));
        Assert.Contains("// leave this, too", File.ReadAllText(LocalPath));
        Assert.Equal("{}", File.ReadAllText(sibling));
    }

    [Theory]
    [InlineData("{ /* unfinished }", "syntax")]
    [InlineData("""{ "tools": {}, /* trailing comma */ }""", "syntax")]
    [InlineData("""{ /* typo */ "tools": { "unknown": 1 } }""", "tools.unknown")]
    [InlineData("""{ "context": { "warnPercent": /* too high */ 101 } }""", "context.warnPercent")]
    public void InvalidJsonc_IsReportedInsteadOfFallingBackOrRewriting(string text, string key)
    {
        File.WriteAllText(Path.ChangeExtension(UserPath, "json"), "{}");
        File.WriteAllText(UserPath, text);

        var error = Assert.Throws<SettingsValidationException>(() => Load());
        Assert.Equal((UserPath, key), (error.FilePath, error.Key));
        Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "tools.maxIterations", "3"));
        Assert.Equal(text, File.ReadAllText(UserPath));
    }

    [Fact]
    public void ClaudeAndNativeMcpFiles_StillRequireStrictJson()
    {
        string claude = Path.Combine(Project, ".claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(claude)!);
        File.WriteAllText(claude, """{ /* comment */ "hooks": {} }""");
        using var warnings = new StringWriter();
        Load(warnings);
        Assert.Contains(claude, warnings.ToString());

        string mcp = Path.Combine(Project, ".mcp.json");
        File.WriteAllText(mcp, """{ /* comment */ "mcpServers": {} }""");
        var error = Assert.Throws<SettingsValidationException>(() => Load());
        Assert.Equal((mcp, "syntax"), (error.FilePath, error.Key));
    }
}
