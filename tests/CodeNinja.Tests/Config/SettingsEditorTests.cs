using System.Runtime.Versioning;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Tests.Session;

namespace CodeNinja.Tests.Config;

/// <summary>
/// <see cref="SettingsEditor"/> behind <c>/config</c>: validated atomic writes to the user, project and local files that
/// keep every other key and the file's mode, and refuse a project write that turns Jev on. Hermetic: the user tier is an
/// XDG override.
/// </summary>
public sealed class SettingsEditorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-settings-editor-").FullName;

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "xdg");
    private string UserPath => Path.Combine(Xdg, "codeninja", "settings.json");
    private string ProjectPath => Path.Combine(Project, ".codeninja", "settings.json");

    public SettingsEditorTests()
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

    private SettingsValue Row(string key) => Editor.List().Single(row => row.Key.Name == key);

    [Fact]
    public void Set_KeepsEveryOtherKeyAndReplacesAnExistingNameIgnoringCase()
    {
        Write(UserPath, """
            {
              "tools": { "maxIterations": 5 },
              "Context": { "maxHandoffs": 2, "WarnPercent": 50, "handoffPercent": 90 },
              "hooks": { "stop": [ { "hooks": [ { "type": "command", "command": "a && b > c" } ] } ] }
            }
            """);

        Editor.Set(SettingsLayer.User, "context.warnPercent", "70");

        string text = File.ReadAllText(UserPath);
        using var file = JsonDocument.Parse(text);
        Assert.Equal(["tools", "Context", "hooks"], file.RootElement.EnumerateObject().Select(p => p.Name));
        var context = file.RootElement.GetProperty("Context");
        Assert.Equal(["maxHandoffs", "warnPercent", "handoffPercent"], context.EnumerateObject().Select(p => p.Name));
        Assert.Equal(70, context.GetProperty("warnPercent").GetInt32());
        // The hook command is written as readable text, not as escapes.
        Assert.Contains("\"a && b > c\"", text);
        var settings = SettingsLoader.LoadAndValidateSettingsFile(UserPath);
        Assert.Equal(5, settings.Tools!.MaxIterations);
        Assert.Equal((2, 70, 90), (settings.Context!.MaxHandoffs, settings.Context.WarnPercent, settings.Context.HandoffPercent));
        Assert.Equal("a && b > c", settings.Hooks!.Stop![0].Hooks![0].Command);
    }

    [Theory]
    [InlineData(null, int.MaxValue, "unlimited")]
    [InlineData(0, int.MaxValue, "unlimited")]
    [InlineData(-1, int.MaxValue, "unlimited")]
    [InlineData(40, 40, "40")]
    public void MaxIterations_OnlyAPositiveNumberLimitsToolRounds(int? configured, int expected, string displayed)
    {
        var tools = new ToolSettings(MaxIterations: configured);
        Assert.Equal(expected, tools.EffectiveMaxIterations);
        var row = SettingsEditor.Values(new Settings(Tools: tools)).Single(row => row.Key.Name == "tools.maxIterations");
        Assert.Equal(displayed, row.Value);
    }

    [Fact]
    public void Harness_ChangingPresetResetsTheSourceAsWellAsTheValue()
    {
        Write(UserPath, """{"harness":{"preset":"custom","tools":["Read"],"repoMapTokens":42}}""");
        Write(ProjectPath, """{"harness":{"preset":"lean"}}""");
        foreach (var name in new[] { "harness.tools", "harness.repoMapTokens" })
        {
            var row = Row(name);
            Assert.Equal(("(none)", SettingsLayer.Default), (row.Value, row.Source));
            var shown = Editor.Show(row.Key);
            Assert.Equal(row, shown.Effective);
            Assert.Equal(SettingsLayer.User, Assert.Single(shown.Layers).Layer);
        }

        var change = Editor.Set(SettingsLayer.User, "harness.repoMapTokens", "64");
        Assert.Equal(ProjectPath, change.OverriddenBy);
        Assert.Null(change.Effective!.Harness!.RepoMapTokens);
        Write(ProjectPath, """{"harness":{"preset":"custom"}}""");
        Assert.Equal(SettingsLayer.User, Row("harness.tools").Source);
        Assert.Null(Editor.Set(SettingsLayer.User, "harness.repoMapTokens", "96").OverriddenBy);
        Assert.Equal("96", Row("harness.repoMapTokens").Value);
    }

    [Theory]
    [InlineData("""{"preset":"custom","tools":["Read","PowerShell"]}""")]
    [InlineData("""{"preset":"custom"}""")]
    public void Harness_AnUnrelatedBudgetDoesNotGetBlamedForAnInvalidToolList(string userHarness)
    {
        Write(UserPath, """{"tools":{"shell":"bash"},"harness": """ + userHarness + "}");
        Write(ProjectPath, """{"harness":{"repoMapTokens":32}}""");
        var error = Assert.Throws<SettingsValidationException>(() => SinkLoggers.UnloggedSettings.Load(Project, null, Xdg, Home, TextWriter.Null));
        Assert.Equal("harness.tools", error.Key);
        Assert.Equal(UserPath, error.FilePath);
    }

    [Fact]
    public void Harness_AHigherPresetCannotMaskAnInvalidUserEdit()
    {
        Write(ProjectPath, """{"harness":{"preset":"lean"}}""");
        var error = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "harness.preset", "custom"));
        Assert.Contains("custom requires", error.Message);
        Assert.False(File.Exists(UserPath));
    }

    [Fact]
    public void Harness_ChangingTheShellOrTheToolListChecksBothBeforeWriting()
    {
        Write(UserPath, """{"tools":{"shell":"bash"},"harness":{"preset":"custom","tools":["Read","Bash"]}}""");
        var config = File.ReadAllText(UserPath);
        var shell = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "tools.shell", "powershell"));
        Assert.Contains("selected shell (PowerShell)", shell.Message);
        Assert.Equal(config, File.ReadAllText(UserPath));
        var list = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.Project, "harness.tools", """["Read","PowerShell"]"""));
        Assert.Contains("selected shell (Bash)", list.Message);
        Assert.False(File.Exists(ProjectPath));
    }

    [Theory]
    [InlineData("tools.maxIterations", "unlimited", int.MaxValue)]
    [InlineData("tools.timeoutSeconds", "120", 120)]
    public void ToolLimits_ZeroInheritsAndNegativeResetsToDefault(string key, string displayDefault, int runtimeDefault)
    {
        int RuntimeLimit()
        {
            var tools = SinkLoggers.UnloggedSettings.Load(Project, null, Xdg, Home, TextWriter.Null).Tools!;
            return key == "tools.maxIterations" ? tools.EffectiveMaxIterations : tools.EffectiveTimeoutSeconds;
        }

        Editor.Set(SettingsLayer.Project, key, "0");
        var row = Row(key);
        Assert.Equal((displayDefault, SettingsLayer.Default), (row.Value, row.Source));

        Assert.Null(Editor.Set(SettingsLayer.User, key, "3").OverriddenBy);
        Assert.Equal(3, RuntimeLimit());
        row = Row(key);
        Assert.Equal(("3", SettingsLayer.User), (row.Value, row.Source));
        var inherited = Editor.Show(row.Key);
        Assert.Equal(row, inherited.Effective);
        Assert.Equal(["3", "0"], inherited.Layers.Select(layer => layer.Value));

        Editor.Set(SettingsLayer.Project, key, "-1");
        Assert.Equal(ProjectPath, Editor.Set(SettingsLayer.User, key, "4").OverriddenBy);
        Assert.Equal(runtimeDefault, RuntimeLimit());
        row = Row(key);
        Assert.Equal((displayDefault, SettingsLayer.Project), (row.Value, row.Source));
        var reset = Editor.Show(row.Key);
        Assert.Equal(row, reset.Effective);
        Assert.Equal(["4", "-1"], reset.Layers.Select(layer => layer.Value));
    }

    [Fact]
    public void LspTimeout_IsOffered_DefaultsTo60_AndASetValueLoads()
    {
        var row = Row("lsp.timeout");
        Assert.Equal("60", row.Key.Default);
        Assert.Equal("60", row.Value);
        Assert.Equal(SettingsLayer.Default, row.Source);
        Assert.False(row.Key.Live);

        Editor.Set(SettingsLayer.User, "lsp.timeout", "30");

        Assert.Equal(30, SettingsLoader.LoadAndValidateSettingsFile(UserPath).Lsp!.Timeout);
        Assert.Equal(30, SinkLoggers.UnloggedSettings.Load(Project, null, Xdg, Home, TextWriter.Null).Lsp!.Timeout);
        Assert.Equal(("30", SettingsLayer.User), (Row("lsp.timeout").Value, Row("lsp.timeout").Source));
    }

    [Fact]
    public void TmuxEnabled_IsANonLiveKey_DefaultsToFalse_AndOnlyABooleanIsAccepted()
    {
        var row = Row("tmux.enabled");
        Assert.Equal("false", row.Key.Default);
        Assert.Equal(("false", SettingsLayer.Default), (row.Value, row.Source));
        Assert.False(row.Key.Live);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "tmux.enabled", "yes"));
        Assert.Equal("cannot set tmux.enabled: Expected boolean value for key 'tmux.enabled'", ex.Message);
        Assert.False(File.Exists(UserPath));

        Editor.Set(SettingsLayer.User, "tmux.enabled", "true");

        Assert.True(SettingsLoader.LoadAndValidateSettingsFile(UserPath).Tmux!.Enabled);
        Assert.Equal(("true", SettingsLayer.User), (Row("tmux.enabled").Value, Row("tmux.enabled").Source));
        Assert.True(Editor.Effective().Tmux!.Enabled);
    }

    [Fact]
    public void TmuxStatusPane_IsANonLiveKey_DefaultsToFalse_AndOnlyABooleanIsAccepted()
    {
        var row = Row("tmux.statusPane");
        Assert.Equal("false", row.Key.Default);
        Assert.Equal(("false", SettingsLayer.Default), (row.Value, row.Source));
        Assert.False(row.Key.Live);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "tmux.statusPane", "yes"));
        Assert.Equal("cannot set tmux.statusPane: Expected boolean value for key 'tmux.statusPane'", ex.Message);
        Assert.False(File.Exists(UserPath));

        Editor.Set(SettingsLayer.User, "tmux.statusPane", "true");

        var tmux = SettingsLoader.LoadAndValidateSettingsFile(UserPath).Tmux!;
        Assert.True(tmux.StatusPane);
        Assert.Null(tmux.Enabled);
        Assert.Equal(("true", SettingsLayer.User), (Row("tmux.statusPane").Value, Row("tmux.statusPane").Source));
        Assert.True(Editor.Effective().Tmux!.StatusPane);
    }

    [Fact]
    public void AgentsRoutingPolicy_IsANonLiveKey_DefaultsToBalanced_AndOnlyAPolicyIsAccepted()
    {
        var row = Row("agents.routing.policy");
        Assert.Equal("\"balanced\"", row.Key.Default);
        Assert.Equal(("\"balanced\"", SettingsLayer.Default), (row.Value, row.Source));
        Assert.False(row.Key.Live);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "agents.routing.policy", "cheapest"));
        Assert.Equal("cannot set agents.routing.policy: Expected 'economy', 'balanced', 'quality-first' or 'latency-first' for key " +
                     "'agents.routing.policy'", ex.Message);
        Assert.False(File.Exists(UserPath));

        Editor.Set(SettingsLayer.Project, "agents.routing.policy", "economy");

        Assert.Equal("economy", SettingsLoader.LoadAndValidateSettingsFile(ProjectPath).Agents!.Routing!.Policy);
        Assert.Equal(("\"economy\"", SettingsLayer.Project), (Row("agents.routing.policy").Value, Row("agents.routing.policy").Source));
        Assert.Equal("economy", RoutingSettings.PolicyOf(Editor.Effective()));
    }

    /// <summary><c>defaultProfile</c> must name a <c>main</c> profile: a <c>sub</c> one never runs a root session.</summary>
    [Fact]
    public void DefaultProfile_NamingASubProfile_IsRefused()
    {
        Write(UserPath, """
            { "profiles": [
              { "name": "m", "type": "main", "provider": "zhipu", "model": "glm-5.3" },
              { "name": "s", "type": "sub", "provider": "codex" }
            ] }
            """);
        string before = File.ReadAllText(UserPath);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "defaultProfile", "S"));

        Assert.Equal("cannot set defaultProfile: profile 's' has type 'sub' and only runs sub-agents", ex.Message);
        Assert.Equal(before, File.ReadAllText(UserPath));
        Editor.Set(SettingsLayer.User, "defaultProfile", "M");
        Assert.Equal("M", SettingsLoader.LoadAndValidateSettingsFile(UserPath).DefaultProfile);
    }

    [Fact]
    public void Effort_ChecksTheDefaultProfileAtTheTargetLayerAndLeavesFailuresUnwritten()
    {
        const string user = """
            { "defaultProfile": "M", "profiles": [
              { "name": "m", "type": "main", "provider": "zhipu", "model": "x", "effort": "high" },
              { "name": "other", "type": "main", "provider": "zhipu", "model": "y" }
            ] }
            """;
        Write(UserPath, user);
        Write(ProjectPath, """
            { "profiles": [ { "name": "m", "type": "main", "provider": "zhipu", "model": "z", "effort": "low|Custom" } ] }
            """);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "effort", "low"));
        Assert.Contains("Unsupported effort 'low' for profile 'm'", ex.Message);
        Assert.Equal(user, File.ReadAllText(UserPath));
        Assert.Empty(Leftovers(UserPath));

        Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.Project, "effort", "high"));
        Editor.Set(SettingsLayer.Project, "effort", "custom");
        Assert.Equal("custom", SettingsLoader.LoadAndValidateSettingsFile(ProjectPath).Effort);
    }

    [Fact]
    public void Effort_WithoutADefaultRequiresSupportFromAnyKnownMainProfile()
    {
        Write(UserPath, """
            { "profiles": [
              { "name": "m", "type": "main", "provider": "zhipu", "model": "x" },
              { "name": "other", "type": "main", "provider": "zhipu", "model": "y", "effort": "Custom" },
              { "name": "s", "type": "sub", "provider": "codex", "effort": "child-only" }
            ] }
            """);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.Project, "effort", "child-only"));
        Assert.Contains("main profile", ex.Message);
        Assert.False(File.Exists(ProjectPath));
        Editor.Set(SettingsLayer.Project, "effort", "CUSTOM");
        Assert.Equal("CUSTOM", Editor.Effective().Effort);
    }

    [Fact]
    public void Effort_WithoutProfilesAllowsACustomLevelButNeverDefault()
    {
        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "effort", "default"));
        Assert.Contains("/config effort --unset", ex.Message);
        Assert.False(File.Exists(UserPath));

        Editor.Set(SettingsLayer.User, "effort", "Custom");
        Assert.Equal("Custom", Editor.Effective().Effort);
    }

    [Fact]
    public void EditorVariable_IsALiveKey_DefaultsToEDITOR_AndOnlyEDITORAndVISUALAreAccepted()
    {
        var row = Row("editor.variable");
        Assert.Equal("\"EDITOR\"", row.Key.Default);
        Assert.Equal(("\"EDITOR\"", SettingsLayer.Default), (row.Value, row.Source));
        Assert.True(row.Key.Live);

        Editor.Set(SettingsLayer.Project, "editor.variable", "VISUAL");
        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "editor.variable", "visual"));

        Assert.Equal("cannot set editor.variable: Expected 'EDITOR' or 'VISUAL' for key 'editor.variable'", ex.Message);
        Assert.False(File.Exists(UserPath));
        Assert.Equal(("\"VISUAL\"", SettingsLayer.Project), (Row("editor.variable").Value, Row("editor.variable").Source));
        Assert.Equal("VISUAL", Editor.Effective().Editor!.Variable);
    }

    [Fact]
    public void Set_AnInvalidValue_LeavesTheFileUnchangedAndQuotesTheLoader()
    {
        const string original = "{ \"context\": { \"warnPercent\": 50 } }";
        Write(UserPath, original);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "context.warnPercent", "300"));

        Assert.Contains("'context.warnPercent'", ex.Message);
        Assert.Equal(original, File.ReadAllText(UserPath));
        Assert.Empty(Leftovers(UserPath));
    }

    [Fact]
    public void Unset_RemovesTheKeyAndTheParentsItLeavesEmpty()
    {
        Write(ProjectPath, """{ "jev": { "search": { "rerank": { "threshold": 0.4 } } }, "context": { "warnPercent": 70, "maxHandoffs": 1 } }""");

        var change = Editor.Unset(SettingsLayer.Project, "jev.search.rerank.threshold");
        Assert.Null(change.Value);
        Editor.Unset(SettingsLayer.Project, "Context.WarnPercent");

        using var file = JsonDocument.Parse(File.ReadAllText(ProjectPath));
        Assert.Equal(["context"], file.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["maxHandoffs"], file.RootElement.GetProperty("context").EnumerateObject().Select(p => p.Name));
        Assert.Equal(SettingsLayer.Default, Row("context.warnPercent").Source);
    }

    [Theory]
    [InlineData(SettingsLayer.Project, "jev.enabled")]
    [InlineData(SettingsLayer.Local, "jev.skill.hint.enabled")]
    public void AProjectLayerWriteThatTurnsJevOn_IsRefused(SettingsLayer target, string key)
    {
        Assert.Throws<SettingsEditException>(() => Editor.Set(target, key, "true"));

        Assert.False(Directory.Exists(Path.Combine(Project, ".codeninja")));
        Editor.Set(target, key, "false");
        Editor.Set(SettingsLayer.User, key, "true");
    }

    [PlatformFact(Needs.Unix)]
    [UnsupportedOSPlatform("windows")]
    public void ANewFileIsOwnerOnly()
    {
        Editor.Set(SettingsLayer.User, "jev.model", "x");

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(UserPath));

        // An existing file keeps its mode.
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        Write(ProjectPath, "{}");
        File.SetUnixFileMode(ProjectPath, mode);

        Editor.Set(SettingsLayer.Project, "jev.model", "y");

        Assert.Equal(mode, File.GetUnixFileMode(ProjectPath));
    }
}
