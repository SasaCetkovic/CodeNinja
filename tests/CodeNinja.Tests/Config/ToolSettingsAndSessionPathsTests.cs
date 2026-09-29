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
    public void SessionFolder_UsesXdgStateHome_AndSanitizesProjectRoot()
    {
        string folder = SessionPaths.GetSessionFolder("/home/u/my.repo_x", xdgStateHome: "/state", home: "/home/u");
        Assert.Equal("/state/codeninja/sessions/-home-u-my-repo-x", folder);
    }

    [Fact]
    public void SessionFolder_FallsBackToLocalState()
    {
        string folder = SessionPaths.GetSessionFolder("/r", xdgStateHome: "", home: "/home/u");
        Assert.Equal("/home/u/.local/state/codeninja/sessions/-r", folder);
    }
}
