using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// Story 9.2: <c>search.sensitiveFiles</c> is validated strictly and merges by union across layers, so a project can add
/// patterns but never remove default or user patterns (NFR16); <c>search.respectIgnore</c> merges as before.
/// </summary>
public sealed class SensitiveFilesSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-sensitive-settings-").FullName;

    public SensitiveFilesSettingsTests()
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

    private Settings Load() => SettingsLoader.Load(Project, null, Xdg, Home, new StringWriter());

    [Theory]
    [InlineData("[\"\", \"!x\", 3]")]
    [InlineData("[\"\"]")]
    [InlineData("[\"   \"]")]
    [InlineData("[\"!x\"]")]
    [InlineData("[\"ok\", \"!.env\"]")]
    [InlineData("[3]")]
    [InlineData("[null]")]
    [InlineData("[[\"a\"]]")]
    [InlineData("\"*.secret\"")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("true")]
    public void InvalidValue_IsASettingsError_NamingFileAndKey(string value)
    {
        foreach (string file in new[] { UserFile, ProjectFile, LocalFile })
        {
            File.WriteAllText(file, $"{{\"search\":{{\"sensitiveFiles\":{value}}}}}");
            var error = Assert.Throws<SettingsValidationException>(Load);
            Assert.Equal("search.sensitiveFiles", error.Key);
            Assert.Equal(file, error.FilePath);
            Assert.Contains(file, error.Message);
            Assert.Contains("(key 'search.sensitiveFiles')", error.Message);
            File.Delete(file);
        }
    }

    [Fact]
    public void BangPattern_ErrorSaysPatternsCanOnlyBeAdded()
    {
        File.WriteAllText(ProjectFile, "{\"search\":{\"sensitiveFiles\":[\"!.env\"]}}");
        var error = Assert.Throws<SettingsValidationException>(Load);
        Assert.Contains("starts with '!'", error.Message);
    }

    [Fact]
    public void Layers_MergeByUnion_LowerFirst_DuplicatesDropped()
    {
        File.WriteAllText(UserFile, "{\"search\":{\"sensitiveFiles\":[\"*.secret\", \"*.secret\"]}}");
        File.WriteAllText(ProjectFile, "{\"search\":{\"sensitiveFiles\":[\"notes/*\", \"*.secret\"]}}");
        File.WriteAllText(LocalFile, "{\"search\":{\"sensitiveFiles\":[\"local/*\", \"notes/*\"]}}");

        var settings = Load();

        Assert.Equal(["*.secret", "notes/*", "local/*"], settings.Search!.SensitiveFiles);
        var matcher = SensitiveFiles.FromSettings(Project, settings);
        Assert.True(matcher.IsSensitive(Path.Combine(Project, "a.secret")));
        Assert.True(matcher.IsSensitive(Path.Combine(Project, "notes", "local.md")));
        Assert.True(matcher.IsSensitive(Path.Combine(Project, "local", "x.txt")));
        Assert.True(matcher.IsSensitive(Path.Combine(Project, ".env")));
    }

    [Theory]
    [InlineData("{\"search\":{\"sensitiveFiles\":[]}}")]
    [InlineData("{\"search\":{}}")]
    [InlineData("{\"search\":{\"respectIgnore\":true}}")]
    [InlineData("{}")]
    public void ProjectLayers_CannotDropUserPatterns(string projectJson)
    {
        File.WriteAllText(UserFile, "{\"search\":{\"sensitiveFiles\":[\"*.secret\"]}}");
        File.WriteAllText(ProjectFile, projectJson);
        File.WriteAllText(LocalFile, projectJson);

        Assert.Equal(["*.secret"], Load().Search!.SensitiveFiles);
    }

    [Fact]
    public void NoLayerSetsIt_MergedListIsNull_AndDefaultsStillApply()
    {
        var settings = Load();
        Assert.Null(settings.Search!.SensitiveFiles);
        Assert.False(settings.Search.RespectIgnore);
        Assert.True(SensitiveFiles.FromSettings(Project, settings).IsSensitive(Path.Combine(Project, ".env")));
    }

    [Fact]
    public void RespectIgnorePresence_IsUnchanged_WhenALayerSetsOnlySensitiveFiles()
    {
        File.WriteAllText(UserFile, "{\"search\":{\"respectIgnore\":true}}");
        File.WriteAllText(ProjectFile, "{\"search\":{\"sensitiveFiles\":[\"x\"]}}");
        var kept = Load().Search!;
        Assert.True(kept.RespectIgnore);
        Assert.Equal(["x"], kept.SensitiveFiles);

        File.WriteAllText(LocalFile, "{\"search\":{\"respectIgnore\":false,\"sensitiveFiles\":[\"y\"]}}");
        var overridden = Load().Search!;
        Assert.False(overridden.RespectIgnore);
        Assert.Equal(["x", "y"], overridden.SensitiveFiles);
    }

    [Fact]
    public void SingleFile_KeepsTheListAndLeavesRespectIgnoreUnset()
    {
        File.WriteAllText(ProjectFile, "{\"search\":{\"sensitiveFiles\":[\"a\", \"b/*\"]}}");
        var settings = SettingsLoader.LoadAndValidateSettingsFile(ProjectFile);
        Assert.Null(settings.Search!.RespectIgnore);
        Assert.Equal(["a", "b/*"], settings.Search.SensitiveFiles);
    }
}
