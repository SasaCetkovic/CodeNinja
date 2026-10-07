using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// <see cref="SettingsEditor"/> behind <c>/config</c>: the catalog's effective values and sources, per-layer reads, and
/// validated atomic writes to the user, project and local files. Hermetic: the user tier is an XDG override.
/// </summary>
public sealed class SettingsEditorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-settings-editor-").FullName;

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "xdg");
    private string UserPath => Path.Combine(Xdg, "codeninja", "settings.json");
    private string ProjectPath => Path.Combine(Project, ".codeninja", "settings.json");
    private string LocalPath => Path.Combine(Project, ".codeninja", "settings.local.json");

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
    public void TheCatalogHasTheSpecifiedKeysAndNoSecretOrListOfHooks()
    {
        var names = SettingsEditor.Catalog.Select(key => key.Name).ToArray();
        Assert.Equal(35, names.Length);
        Assert.Contains("defaultProfile", names);
        Assert.Contains("jev.hook.askBrake.threshold", names);
        Assert.Contains("tools.bash.readOnlyPrefixes", names);
        Assert.Contains("tools.shell", names);
        Assert.Contains("tools.powershell.timeout", names);
        Assert.Contains("tools.powershell.readOnlyPrefixes", names);
        Assert.DoesNotContain("jev.apiKey", names);
        Assert.DoesNotContain(names, name => name.StartsWith("profiles", StringComparison.Ordinal) ||
            name.StartsWith("mcp.servers", StringComparison.Ordinal) || name == "hooks.stop");
        Assert.Equal(["hooks.maxStopContinuations", "context.warnPercent", "handoff.testCommands"],
            SettingsEditor.Catalog.Where(key => key.Live).Select(key => key.Name));
    }

    [Fact]
    public void List_WithoutFiles_ShowsEveryKeyFromTheDefaults()
    {
        var rows = Editor.List();
        Assert.Equal(SettingsEditor.Catalog, rows.Select(row => row.Key));
        Assert.All(rows, row => Assert.Equal(SettingsLayer.Default, row.Source));
        Assert.Equal("60", rows.Single(r => r.Key.Name == "context.warnPercent").Value);
        Assert.Equal("(none)", rows.Single(r => r.Key.Name == "defaultProfile").Value);
        Assert.Equal("\"allow\"", rows.Single(r => r.Key.Name == "hooks.askDefault").Value);
        Assert.Equal("false", rows.Single(r => r.Key.Name == "jev.enabled").Value);
        Assert.Equal("0.7", rows.Single(r => r.Key.Name == "jev.skill.hint.threshold").Value);
        Assert.Equal("[\"dotnet test\",\"npm test\",\"pytest\",\"go test\",\"cargo test\"]",
            rows.Single(r => r.Key.Name == "handoff.testCommands").Value);
    }

    [Fact]
    public void ShellKeys_ShowThePlatformDefaultAndTheirOwnDefaults_AndAnUnsupportedShellIsRefused()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? "\"powershell\"" : "\"bash\"", Row("tools.shell").Value);
        Assert.Equal("600", Row("tools.powershell.timeout").Value);
        Assert.Equal("[\"git log\",\"git diff\",\"git show\",\"git status\",\"git blame\",\"Get-ChildItem\",\"Get-Content\"," +
            "\"Get-Item\",\"Get-Location\",\"Select-String\",\"Test-Path\",\"Resolve-Path\",\"ls\",\"dir\",\"cat\",\"pwd\",\"rg\"]",
            Row("tools.powershell.readOnlyPrefixes").Value);

        Editor.Set(SettingsLayer.Project, "tools.shell", "powershell");
        Editor.Set(SettingsLayer.Project, "tools.powershell.readOnlyPrefixes", """["Get-Content"]""");
        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.Local, "tools.shell", "zsh"));

        Assert.Equal("cannot set tools.shell: Expected 'bash' or 'powershell' for key 'tools.shell'", ex.Message);
        Assert.False(File.Exists(LocalPath));
        Assert.Equal(("\"powershell\"", SettingsLayer.Project), (Row("tools.shell").Value, Row("tools.shell").Source));
        var settings = Editor.Effective();
        Assert.Equal("powershell", settings.Tools!.Shell);
        Assert.Equal(["Get-Content"], settings.Tools.PowerShell!.ReadOnlyPrefixes!);
    }

    [Fact]
    public void List_ShowsTheHighestLayerThatSetsAKey()
    {
        Write(UserPath, """{ "context": { "warnPercent": 70 }, "tools": { "maxIterations": 60 } }""");
        Write(ProjectPath, """{ "context": { "warnPercent": 50 } }""");
        Write(LocalPath, """{ "search": { "respectIgnore": true } }""");

        Assert.Equal(("50", SettingsLayer.Project), (Row("context.warnPercent").Value, Row("context.warnPercent").Source));
        Assert.Equal(("60", SettingsLayer.User), (Row("tools.maxIterations").Value, Row("tools.maxIterations").Source));
        Assert.Equal(("true", SettingsLayer.Local), (Row("search.respectIgnore").Value, Row("search.respectIgnore").Source));
        Assert.Equal(("120", SettingsLayer.Default), (Row("tools.timeoutSeconds").Value, Row("tools.timeoutSeconds").Source));
    }

    [Fact]
    public void List_AProjectJevSwitchTheLoaderIgnoresIsNotItsSource()
    {
        Write(ProjectPath, """{ "jev": { "enabled": true } }""");

        Assert.Equal(("false", SettingsLayer.Default), (Row("jev.enabled").Value, Row("jev.enabled").Source));
        var (layers, _) = Editor.Show(SettingsEditor.Require("jev.enabled"));
        Assert.True(Assert.Single(layers).Ignored);
    }

    [Fact]
    public void Show_ListsEachLayerThatSetsTheKeyAndTheEffectiveValue()
    {
        Write(UserPath, """{ "context": { "warnPercent": 70 } }""");
        Write(LocalPath, """{ "Context": { "WarnPercent": 40 } }""");

        var (layers, effective) = Editor.Show(SettingsEditor.Require("CONTEXT.warnpercent"));

        Assert.Equal([(SettingsLayer.User, UserPath, "70"), (SettingsLayer.Local, LocalPath, "40")],
            layers.Select(l => (l.Layer, l.Path, l.Value)));
        Assert.Equal(("context.warnPercent", "40", SettingsLayer.Local), (effective.Key.Name, effective.Value, effective.Source));
    }

    [Fact]
    public void UnknownKey_NamesItAndPointsToTheList()
    {
        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "context.nope", "1"));
        Assert.Equal("unknown setting 'context.nope'; type /config to list the settings", ex.Message);
        Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "jev.apiKey", "x"));
        Assert.Throws<SettingsEditException>(() => Editor.Unset(SettingsLayer.User, "profiles"));
        Assert.False(File.Exists(UserPath));
    }

    [Fact]
    public void Set_CreatesAMissingFileAndFolderWithOnlyThatKey_AndTheNextStartUsesIt()
    {
        var change = Editor.Set(SettingsLayer.User, "context.warnPercent", "70");

        Assert.Equal((UserPath, "70", null), (change.Path, change.Value, change.OverriddenBy));
        Assert.Equal("{\n  \"context\": {\n    \"warnPercent\": 70\n  }\n}\n", File.ReadAllText(UserPath));
        Assert.Equal(70, change.Effective!.Context!.WarnPercent);
        Assert.Equal(70, SettingsLoader.Load(Project, xdgConfigHomeOverride: Xdg, userHomeOverride: Home,
            stderr: TextWriter.Null).Context!.WarnPercent);
        Assert.Empty(Leftovers(UserPath));
    }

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

        Assert.Equal("""
            {
              "tools": {
                "maxIterations": 5
              },
              "Context": {
                "maxHandoffs": 2,
                "warnPercent": 70,
                "handoffPercent": 90
              },
              "hooks": {
                "stop": [
                  {
                    "hooks": [
                      {
                        "type": "command",
                        "command": "a && b > c"
                      }
                    ]
                  }
                ]
              }
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(UserPath));
    }

    [Fact]
    public void Set_ReadsTheValueAsJsonOrElseAsAString()
    {
        Editor.Set(SettingsLayer.User, "hooks.askDefault", "deny");
        Editor.Set(SettingsLayer.User, "tools.bash.readOnlyPrefixes", """["git log", "ls"]""");
        Editor.Set(SettingsLayer.User, "jev.model", "\"jev-2\"");
        var change = Editor.Set(SettingsLayer.User, "jev.search.rerank.threshold", "0.5");

        Assert.Equal("0.5", change.Value);
        var settings = SettingsLoader.LoadAndValidateSettingsFile(UserPath);
        Assert.Equal("deny", settings.Hooks!.AskDefault);
        Assert.Equal(["git log", "ls"], settings.Tools!.Bash!.ReadOnlyPrefixes!);
        Assert.Equal("jev-2", settings.Jev!.Model);
        Assert.Equal(0.5, settings.Jev.Search!.Rerank!.Threshold);
        Assert.Equal("\"deny\"", Row("hooks.askDefault").Value);
    }

    [Fact]
    public void Set_AnInvalidValue_LeavesTheFileUnchangedAndQuotesTheLoader()
    {
        const string original = "{ \"context\": { \"warnPercent\": 50 } }";
        Write(UserPath, original);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.User, "context.warnPercent", "300"));

        Assert.Equal("cannot set context.warnPercent: Expected an integer from 1 to 100 for key 'context.warnPercent'", ex.Message);
        Assert.Equal(original, File.ReadAllText(UserPath));
        Assert.Empty(Leftovers(UserPath));
    }

    [Fact]
    public void Set_AnInvalidValueForAMissingFile_CreatesNeitherFileNorFolder()
    {
        Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.Project, "hooks.askDefault", "maybe"));

        Assert.False(Directory.Exists(Path.GetDirectoryName(ProjectPath)));
    }

    [Fact]
    public void ATargetThatFailsValidation_IsNeverWritten()
    {
        const string broken = "{ \"tools\": { \"bogus\": 1 } }";
        Write(LocalPath, broken);

        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.Local, "search.respectIgnore", "true"));

        Assert.StartsWith("cannot set search.respectIgnore: Error in settings file '", ex.Message);
        Assert.Contains("Unknown key 'bogus'", ex.Message);
        Assert.Equal(broken, File.ReadAllText(LocalPath));
        Assert.Throws<SettingsEditException>(() => Editor.Unset(SettingsLayer.Local, "tools.bogus"));
        Assert.Equal(broken, File.ReadAllText(LocalPath));
    }

    [Fact]
    public void ATargetThatRepeatsAName_IsEditedOrRefusedButNeverBroken()
    {
        const string repeated = "{ \"context\": { \"warnPercent\": 50 }, \"context\": { \"maxHandoffs\": 1 } }";
        Write(UserPath, repeated);

        try
        {
            Editor.Set(SettingsLayer.User, "context.warnPercent", "70");
            Assert.Equal(70, SettingsLoader.LoadAndValidateSettingsFile(UserPath).Context!.WarnPercent);
        }
        catch (SettingsEditException)
        {
            Assert.Equal(repeated, File.ReadAllText(UserPath));
        }
    }

    [Fact]
    public void Unset_RemovesTheKeyAndTheParentsItLeavesEmpty()
    {
        Write(ProjectPath, """{ "jev": { "search": { "rerank": { "threshold": 0.4 } } }, "context": { "warnPercent": 70, "maxHandoffs": 1 } }""");

        var change = Editor.Unset(SettingsLayer.Project, "jev.search.rerank.threshold");
        Assert.Null(change.Value);
        Editor.Unset(SettingsLayer.Project, "Context.WarnPercent");

        Assert.Equal("{\n  \"context\": {\n    \"maxHandoffs\": 1\n  }\n}\n", File.ReadAllText(ProjectPath));
        Assert.Equal(SettingsLayer.Default, Row("context.warnPercent").Source);
    }

    [Fact]
    public void Unset_AKeyTheTargetDoesNotSet_SaysSo()
    {
        var missing = Assert.Throws<SettingsEditException>(() => Editor.Unset(SettingsLayer.User, "context.warnPercent"));
        Assert.Equal($"cannot unset context.warnPercent: not set in '{UserPath}'", missing.Message);

        Write(UserPath, """{ "context": { "maxHandoffs": 1 } }""");
        var absent = Assert.Throws<SettingsEditException>(() => Editor.Unset(SettingsLayer.User, "context.warnPercent"));
        Assert.Equal($"cannot unset context.warnPercent: not set in '{UserPath}'", absent.Message);
    }

    [Fact]
    public void Set_InAShadowedLayer_NamesTheFileThatOverridesIt()
    {
        Write(ProjectPath, """{ "context": { "warnPercent": 50 } }""");
        Write(LocalPath, """{ "context": { "warnPercent": 40 } }""");

        var change = Editor.Set(SettingsLayer.User, "context.warnPercent", "70");

        Assert.Equal(LocalPath, change.OverriddenBy);
        Assert.Equal(40, change.Effective!.Context!.WarnPercent);
        Assert.Null(Editor.Set(SettingsLayer.Local, "context.warnPercent", "30").OverriddenBy);
    }

    [Fact]
    public void Set_UnderAJoinedListOrAnIgnoredJevSwitch_HasNoOverride()
    {
        Write(ProjectPath, """{ "search": { "sensitiveFiles": ["*.pem"] }, "jev": { "enabled": true } }""");

        var joined = Editor.Set(SettingsLayer.User, "search.sensitiveFiles", """["*.key"]""");
        var jev = Editor.Set(SettingsLayer.User, "jev.enabled", "true");

        Assert.Null(joined.OverriddenBy);
        Assert.Equal(["*.key", "*.pem"], joined.Effective!.Search!.SensitiveFiles!);
        Assert.Null(jev.OverriddenBy);
        Assert.True(jev.Effective!.Jev!.Enabled);
    }

    [Fact]
    public void Set_WritesTheProjectAndLocalFiles()
    {
        Editor.Set(SettingsLayer.Local, "search.respectIgnore", "true");
        Editor.Set(SettingsLayer.Project, "codeIntel.repoMapTokens", "1024");

        Assert.True(SettingsLoader.LoadAndValidateSettingsFile(LocalPath).Search!.RespectIgnore);
        Assert.Equal(1024, SettingsLoader.LoadAndValidateSettingsFile(ProjectPath).CodeIntel!.RepoMapTokens);
        Assert.False(File.Exists(UserPath));
    }

    [Theory]
    [InlineData(SettingsLayer.Project, "jev.enabled")]
    [InlineData(SettingsLayer.Local, "jev.skill.hint.enabled")]
    public void AProjectLayerWriteThatTurnsJevOn_IsRefused(SettingsLayer target, string key)
    {
        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(target, key, "true"));

        Assert.Contains("only user settings can turn Jev", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(Project, ".codeninja")));
        Editor.Set(target, key, "false");
        Editor.Set(SettingsLayer.User, key, "true");
    }

    [Fact]
    public void DefaultProfile_MustNameAKnownProfile()
    {
        Write(ProjectPath, """{ "profiles": { "mine": { "modelId": "m" } } }""");

        var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(SettingsLayer.Project, "defaultProfile", "nope"));
        Assert.StartsWith("cannot set defaultProfile: unknown profile 'nope'; known profiles: ", ex.Message);
        Assert.Contains("mine", ex.Message);

        Editor.Set(SettingsLayer.Project, "defaultProfile", "MINE");
        Editor.Set(SettingsLayer.User, "defaultProfile", BuiltInProfiles.DefaultName);
        Assert.Equal("\"MINE\"", Row("defaultProfile").Value);
    }

    [Fact]
    public void DefaultProfile_CannotNameAProfileThatOnlyAHigherLayerDefines()
    {
        Write(LocalPath, """{ "profiles": { "mine": { "modelId": "m" } } }""");

        foreach (var target in new[] { SettingsLayer.User, SettingsLayer.Project })
        {
            var ex = Assert.Throws<SettingsEditException>(() => Editor.Set(target, "defaultProfile", "mine"));
            Assert.StartsWith("cannot set defaultProfile: unknown profile 'mine'; known profiles: ", ex.Message);
        }
        Assert.False(File.Exists(UserPath));
        Assert.False(File.Exists(ProjectPath));

        Editor.Set(SettingsLayer.Local, "defaultProfile", "mine");
    }

    [Fact]
    public void AnExistingFileKeepsItsMode()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        Write(UserPath, "{}");
        File.SetUnixFileMode(UserPath, mode);

        Editor.Set(SettingsLayer.User, "jev.model", "x");

        Assert.Equal(mode, File.GetUnixFileMode(UserPath));
    }

    [Fact]
    public void Set_WhileAnotherLayerIsInvalid_SavesWithoutTheEffectiveSettings()
    {
        Write(LocalPath, "{ \"tools\": { \"bogus\": 1 } }");

        var change = Editor.Set(SettingsLayer.User, "context.warnPercent", "70");

        Assert.Equal(70, SettingsLoader.LoadAndValidateSettingsFile(UserPath).Context!.WarnPercent);
        Assert.Null(change.Effective);
        Assert.Null(change.OverriddenBy);
    }

    [Fact]
    public void WithoutAUserSettingsFolder_SetAndUnsetRefuseAndWriteNothing()
    {
        // A relative XDG folder is ignored, and an empty home leaves a relative path.
        var editor = new SettingsEditor(Project, "relative", "");
        Assert.False(Path.IsPathFullyQualified(editor.PathOf(SettingsLayer.User)));

        var set = Assert.Throws<SettingsEditException>(() => editor.Set(SettingsLayer.User, "context.warnPercent", "70"));
        var unset = Assert.Throws<SettingsEditException>(() => editor.Unset(SettingsLayer.User, "context.warnPercent"));

        Assert.Equal("cannot set context.warnPercent: no user settings folder", set.Message);
        Assert.Equal("cannot unset context.warnPercent: no user settings folder", unset.Message);
        Assert.False(File.Exists(Path.GetFullPath(editor.PathOf(SettingsLayer.User))));
    }

    [Fact]
    public void ANewFileIsOwnerOnly()
    {
        if (OperatingSystem.IsWindows()) return;

        Editor.Set(SettingsLayer.User, "jev.model", "x");

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(UserPath));
    }

    [Fact]
    public void Set_ThroughASymbolicLink_WritesTheLinkedFile()
    {
        if (OperatingSystem.IsWindows()) return;
        string real = Path.Combine(_root, "dotfiles", "settings.json");
        Write(real, "{}");
        Directory.CreateDirectory(Path.GetDirectoryName(UserPath)!);
        File.CreateSymbolicLink(UserPath, real);
        File.SetUnixFileMode(real, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Editor.Set(SettingsLayer.User, "claude.skills", "false");

        Assert.NotNull(new FileInfo(UserPath).LinkTarget);
        Assert.False(SettingsLoader.LoadAndValidateSettingsFile(real).Claude!.Skills);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(real));
    }
}
