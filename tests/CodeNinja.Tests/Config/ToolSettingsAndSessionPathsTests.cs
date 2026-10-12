using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

public class ToolSettingsAndSessionPathsTests
{
    private static string WriteTemp(string json)
    {
        string file = Path.GetTempFileName();
        File.WriteAllText(file, json);
        return file;
    }

    [Fact]
    public void Defaults_MaxIterations40_Timeout120()
    {
        var tools = BuiltInProfiles.GetDefaultSettings().Tools!;
        Assert.Equal(40, tools.MaxIterations);
        Assert.Equal(120, tools.TimeoutSeconds);
        Assert.Equal(10000, tools.MaxResultChars);
    }

    [Fact]
    public void UnsetToolKeys_AreNull_AndAZeroStillCountsAsUnsetInTheMerge()
    {
        string file = WriteTemp("""{ "tools": { "maxIterations": 0, "timeoutSeconds": 9 } }""");
        try
        {
            var loaded = SettingsLoader.LoadAndValidateSettingsFile(file);
            Assert.Null(loaded.Tools!.MaxResultChars);
            Assert.Equal(0, loaded.Tools.MaxIterations);

            var lower = new Settings(Tools: new ToolSettings(MaxResultChars: 500, MaxIterations: 7));
            var merged = SettingsLoader.MergeSettings(lower, loaded);

            Assert.Equal(500, merged.Tools!.MaxResultChars);
            Assert.Equal(7, merged.Tools.MaxIterations);
            Assert.Equal(9, merged.Tools.TimeoutSeconds);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void EffectiveToolValues_FallBackToTheDefaults()
    {
        var unset = new ToolSettings();
        Assert.Equal(ToolSettings.DefaultMaxResultChars, unset.EffectiveMaxResultChars);
        Assert.Equal(ToolSettings.DefaultMaxIterations, unset.EffectiveMaxIterations);
        Assert.Equal(ToolSettings.DefaultTimeoutSeconds, unset.EffectiveTimeoutSeconds);

        var set = new ToolSettings(5, -1, 0);
        Assert.Equal(5, set.EffectiveMaxResultChars);
        Assert.Equal(ToolSettings.DefaultMaxIterations, set.EffectiveMaxIterations);
        Assert.Equal(ToolSettings.DefaultTimeoutSeconds, set.EffectiveTimeoutSeconds);
        Assert.DoesNotContain("Effective", System.Text.Json.JsonSerializer.Serialize(set), StringComparison.Ordinal);
    }

    [Fact]
    public void NewToolKeys_LoadAndMergeOverDefaults()
    {
        string file = WriteTemp("""{ "tools": { "maxIterations": 5, "timeoutSeconds": 9 } }""");
        try
        {
            var loaded = SettingsLoader.LoadAndValidateSettingsFile(file);
            var merged = SettingsLoader.MergeSettings(BuiltInProfiles.GetDefaultSettings(), loaded);

            Assert.Equal(5, merged.Tools!.MaxIterations);
            Assert.Equal(9, merged.Tools.TimeoutSeconds);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ToolKeys_FromDifferentLayers_DoNotResetEachOther()
    {
        string userFile = WriteTemp("""{ "tools": { "maxResultChars": 5000 } }""");
        string projectFile = WriteTemp("""{ "tools": { "maxIterations": 7 } }""");
        try
        {
            var merged = SettingsLoader.MergeSettings(
                SettingsLoader.MergeSettings(BuiltInProfiles.GetDefaultSettings(), SettingsLoader.LoadAndValidateSettingsFile(userFile)),
                SettingsLoader.LoadAndValidateSettingsFile(projectFile));

            Assert.Equal(5000, merged.Tools!.MaxResultChars);
            Assert.Equal(7, merged.Tools.MaxIterations);
            Assert.Equal(120, merged.Tools.TimeoutSeconds);
        }
        finally
        {
            File.Delete(userFile);
            File.Delete(projectFile);
        }
    }

    [Fact]
    public void Merge_ZeroIsUnset_PerField()
    {
        var lower = new Settings(Tools: new ToolSettings(MaxResultChars: 1, MaxIterations: 2, TimeoutSeconds: 3));
        var higher = new Settings(Tools: new ToolSettings(MaxResultChars: 0, MaxIterations: 20, TimeoutSeconds: 0));

        var merged = SettingsLoader.MergeSettings(lower, higher).Tools!;

        Assert.Equal(1, merged.MaxResultChars);
        Assert.Equal(20, merged.MaxIterations);
        Assert.Equal(3, merged.TimeoutSeconds);
    }

    [Theory]
    [InlineData("maxIterations")]
    [InlineData("timeoutSeconds")]
    public void NewToolKeys_WrongType_ThrowsNamingKey(string key)
    {
        string file = WriteTemp($$"""{ "tools": { "{{key}}": "many" } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal($"tools.{key}", ex.Key);
            Assert.Equal(file, ex.FilePath);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void UnknownToolKey_StillThrows()
    {
        string file = WriteTemp("""{ "tools": { "maxIteration": 3 } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal("tools.maxIteration", ex.Key);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void BashTimeout_DefaultsUnset_CapIs600()
    {
        Assert.Null(BuiltInProfiles.GetDefaultSettings().Tools!.Bash?.Timeout);
        Assert.Equal(600, BashToolSettings.DefaultTimeoutSeconds);
    }

    [Fact]
    public void BashTimeout_LoadsAndMerges_HigherLayerWins_AndOtherToolKeysKept()
    {
        string userFile = WriteTemp("""{ "tools": { "bash": { "timeout": 30 }, "maxIterations": 9 } }""");
        string projectFile = WriteTemp("""{ "tools": { "bash": { "timeout": 5 } } }""");
        string emptyFile = WriteTemp("""{ "tools": { "maxResultChars": 77 } }""");
        try
        {
            var user = SettingsLoader.MergeSettings(BuiltInProfiles.GetDefaultSettings(), SettingsLoader.LoadAndValidateSettingsFile(userFile));
            Assert.Equal(30, user.Tools!.Bash!.Timeout);

            var project = SettingsLoader.MergeSettings(user, SettingsLoader.LoadAndValidateSettingsFile(projectFile));
            Assert.Equal(5, project.Tools!.Bash!.Timeout);
            Assert.Equal(9, project.Tools.MaxIterations);

            var top = SettingsLoader.MergeSettings(project, SettingsLoader.LoadAndValidateSettingsFile(emptyFile));
            Assert.Equal(5, top.Tools!.Bash!.Timeout);
            Assert.Equal(77, top.Tools.MaxResultChars);
        }
        finally
        {
            File.Delete(userFile);
            File.Delete(projectFile);
            File.Delete(emptyFile);
        }
    }

    [Fact]
    public void BashTimeout_MergeRecords_NullTimeoutDoesNotOverride()
    {
        var lower = new Settings(Tools: new ToolSettings(Bash: new BashToolSettings(40)));
        var higher = new Settings(Tools: new ToolSettings(Bash: new BashToolSettings()));

        Assert.Equal(40, SettingsLoader.MergeSettings(lower, higher).Tools!.Bash!.Timeout);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("1.5")]
    [InlineData("\"10\"")]
    [InlineData("true")]
    public void BashTimeout_Invalid_ThrowsNamingKey(string value)
    {
        string file = WriteTemp($$"""{ "tools": { "bash": { "timeout": {{value}} } } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal("tools.bash.timeout", ex.Key);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("""{ "tools": { "bash": { "timeoutMs": 3 } } }""", "tools.bash.timeoutMs")]
    [InlineData("""{ "tools": { "bash": 5 } }""", "tools.bash")]
    public void BashSettings_UnknownOrMalformed_ThrowsNamingKey(string json, string key)
    {
        string file = WriteTemp(json);
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal(key, ex.Key);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ReadOnlyPrefixes_DefaultUnset_DefaultListMatchesSpec()
    {
        Assert.Null(BuiltInProfiles.GetDefaultSettings().Tools!.Bash?.ReadOnlyPrefixes);
        Assert.Equal(
            ["git log", "git diff", "git show", "git status", "git blame", "ls", "cat", "head", "tail", "wc", "pwd", "grep", "rg"],
            BashToolSettings.DefaultReadOnlyPrefixes);
    }

    [Fact]
    public void ReadOnlyPrefixes_LoadAndMerge_HigherListReplacesLower_TimeoutKept()
    {
        string userFile = WriteTemp("""{ "tools": { "bash": { "readOnlyPrefixes": ["ls", "git log"], "timeout": 30 } } }""");
        string projectFile = WriteTemp("""{ "tools": { "bash": { "readOnlyPrefixes": ["dotnet --info"] } } }""");
        try
        {
            var user = SettingsLoader.LoadAndValidateSettingsFile(userFile);
            Assert.Equal(["ls", "git log"], user.Tools!.Bash!.ReadOnlyPrefixes);

            var merged = SettingsLoader.MergeSettings(
                SettingsLoader.MergeSettings(BuiltInProfiles.GetDefaultSettings(), user),
                SettingsLoader.LoadAndValidateSettingsFile(projectFile));
            Assert.Equal(["dotnet --info"], merged.Tools!.Bash!.ReadOnlyPrefixes);
            Assert.Equal(30, merged.Tools.Bash.Timeout);

            var noOverride = SettingsLoader.MergeSettings(user, new Settings(Tools: new ToolSettings(Bash: new BashToolSettings(Timeout: 5))));
            Assert.Equal(["ls", "git log"], noOverride.Tools!.Bash!.ReadOnlyPrefixes);
        }
        finally
        {
            File.Delete(userFile);
            File.Delete(projectFile);
        }
    }

    [Theory]
    [InlineData("\"ls\"")]
    [InlineData("[\"ls\", \"\"]")]
    [InlineData("[\"ls\", 3]")]
    [InlineData("[\"   \"]")]
    [InlineData("{}")]
    public void ReadOnlyPrefixes_Invalid_ThrowsNamingKey(string value)
    {
        string file = WriteTemp($$"""{ "tools": { "bash": { "readOnlyPrefixes": {{value}} } } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal("tools.bash.readOnlyPrefixes", ex.Key);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ShellAndPowerShell_DefaultUnset_DefaultListMatchesSpec()
    {
        var tools = BuiltInProfiles.GetDefaultSettings().Tools!;
        Assert.Null(tools.Shell);
        Assert.Null(tools.PowerShell);
        Assert.Equal(600, PowerShellToolSettings.DefaultTimeoutSeconds);
        Assert.Equal(
            ["git log", "git diff", "git show", "git status", "git blame", "Get-ChildItem", "Get-Content", "Get-Item",
             "Get-Location", "Select-String", "Test-Path", "Resolve-Path", "ls", "dir", "cat", "pwd", "rg"],
            PowerShellToolSettings.DefaultReadOnlyPrefixes);
    }

    [Fact]
    public void ShellAndPowerShell_LoadAndMerge_HigherLayerWins_AndAShellOnlyFileKeepsTheOtherToolKeys()
    {
        string userFile = WriteTemp("""
            { "tools": { "shell": "powershell", "maxIterations": 9, "bash": { "timeout": 30 },
                         "powershell": { "readOnlyPrefixes": ["Get-Content"], "timeout": 20 } } }
            """);
        string projectFile = WriteTemp("""{ "tools": { "powershell": { "readOnlyPrefixes": ["git log", "Test-Path"] } } }""");
        string shellOnlyFile = WriteTemp("""{ "tools": { "shell": "bash" } }""");
        try
        {
            var user = SettingsLoader.MergeSettings(BuiltInProfiles.GetDefaultSettings(), SettingsLoader.LoadAndValidateSettingsFile(userFile));
            Assert.Equal("powershell", user.Tools!.Shell);
            Assert.Equal(["Get-Content"], user.Tools.PowerShell!.ReadOnlyPrefixes);

            var project = SettingsLoader.MergeSettings(user, SettingsLoader.LoadAndValidateSettingsFile(projectFile));
            Assert.Equal("powershell", project.Tools!.Shell);
            Assert.Equal(["git log", "Test-Path"], project.Tools.PowerShell!.ReadOnlyPrefixes);
            Assert.Equal(20, project.Tools.PowerShell.Timeout);

            var top = SettingsLoader.MergeSettings(project, SettingsLoader.LoadAndValidateSettingsFile(shellOnlyFile));
            Assert.Equal("bash", top.Tools!.Shell);
            Assert.Equal(project.Tools with { Shell = "bash" }, top.Tools);
            Assert.Equal(9, top.Tools.MaxIterations);
            Assert.Equal(30, top.Tools.Bash!.Timeout);
        }
        finally
        {
            File.Delete(userFile);
            File.Delete(projectFile);
            File.Delete(shellOnlyFile);
        }
    }

    [Theory]
    [InlineData("\"zsh\"")]
    [InlineData("1")]
    [InlineData("\"\"")]
    [InlineData("\"PowerShell\"")]
    [InlineData("null")]
    [InlineData("[\"bash\"]")]
    public void Shell_Invalid_ThrowsNamingKey(string value)
    {
        string file = WriteTemp($$"""{ "tools": { "shell": {{value}} } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal("tools.shell", ex.Key);
            Assert.Equal("Expected 'bash' or 'powershell' for key 'tools.shell'", ex.Reason);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("""{ "tools": { "powershell": { "timeout": 0 } } }""", "tools.powershell.timeout")]
    [InlineData("""{ "tools": { "powershell": { "readOnlyPrefixes": ["ls", " "] } } }""", "tools.powershell.readOnlyPrefixes")]
    [InlineData("""{ "tools": { "powershell": { "timeoutMs": 3 } } }""", "tools.powershell.timeoutMs")]
    [InlineData("""{ "tools": { "powershell": "pwsh" } }""", "tools.powershell")]
    public void PowerShellSettings_InvalidUnknownOrMalformed_ThrowsNamingKey(string json, string key)
    {
        string file = WriteTemp(json);
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal(key, ex.Key);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void SessionFolder_UsesXdgStateHome_AndSanitizesProjectRoot_WithHashSuffix()
    {
        string folder = SessionPaths.GetSessionFolder("/home/u/my.repo_x", xdgStateHome: "/state", home: "/home/u");
        // Golden value: SHA-256("/home/u/my.repo_x") truncated to 12 hex chars. A change here orphans existing sessions.
        Assert.Equal("/state/codeninja/sessions/-home-u-my-repo-x-bff23fb8400d", folder);
    }

    [Fact]
    public void SessionFolder_FallsBackToLocalState()
    {
        string folder = SessionPaths.GetSessionFolder("/r", xdgStateHome: "", home: "/home/u");
        Assert.Equal("/home/u/.local/state/codeninja/sessions/-r-6588117f7b51", folder);
    }

    // DW-181: a relative XDG_STATE_HOME is ignored (the XDG spec), so sessions never land under the current folder.
    [Theory]
    [InlineData("relative/state")]
    [InlineData("./state")]
    [InlineData("state")]
    [InlineData("~/state")]
    [InlineData(" ")]
    public void SessionFolder_RelativeOrBlankXdgStateHome_FallsBackToLocalState(string xdgStateHome)
    {
        string folder = SessionPaths.GetSessionFolder("/r", xdgStateHome: xdgStateHome, home: "/home/u");
        Assert.Equal("/home/u/.local/state/codeninja/sessions/-r-6588117f7b51", folder);
    }

    [Theory]
    [InlineData("/home/u/my.repo", "/home/u/my-repo")]
    [InlineData("/a/b-c", "/a/b/c")]
    public void SessionFolder_DistinctRootsWithSameSanitizedPrefix_GetDifferentFolders(string rootA, string rootB)
    {
        string a = SessionPaths.GetSessionFolder(rootA, xdgStateHome: "/state");
        string b = SessionPaths.GetSessionFolder(rootB, xdgStateHome: "/state");

        string nameA = Path.GetFileName(a);
        string nameB = Path.GetFileName(b);
        Assert.Equal(nameA[..^13], nameB[..^13]);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void SessionFolder_IsStableAcrossCalls()
    {
        Assert.Equal(
            SessionPaths.GetSessionFolder("/home/u/proj", xdgStateHome: "/state"),
            SessionPaths.GetSessionFolder("/home/u/proj", xdgStateHome: "/state"));
    }

    [Fact]
    public void SessionFolder_TrailingSeparator_MapsToSameFolder()
    {
        Assert.Equal(
            SessionPaths.GetSessionFolder("/r", xdgStateHome: "/state"),
            SessionPaths.GetSessionFolder("/r/", xdgStateHome: "/state"));
    }

    [Fact]
    public void SessionFolder_RelativeRoot_MatchesFullPath()
    {
        Assert.Equal(
            SessionPaths.GetSessionFolder(Path.GetFullPath("."), xdgStateHome: "/state"),
            SessionPaths.GetSessionFolder(".", xdgStateHome: "/state"));
    }

    [Theory]
    [InlineData("/home/u/my.repo_x")]
    [InlineData("/a/b c/ünï")]
    [InlineData(".")]
    public void SanitizeProjectRoot_ContainsOnlyAsciiAlphanumericsAndDashes(string root)
    {
        string name = SessionPaths.SanitizeProjectRoot(root);
        Assert.Matches("^[A-Za-z0-9-]+-[0-9a-f]{12}$", name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void SessionFolder_BlankRoot_Throws(string root)
    {
        Assert.ThrowsAny<ArgumentException>(() => SessionPaths.GetSessionFolder(root, xdgStateHome: "/state"));
    }
}
