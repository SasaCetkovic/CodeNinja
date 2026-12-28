using CodeNinja.Config;
using CodeNinja.Exceptions;

namespace CodeNinja.Tests.Config;

/// <summary>
/// Story 9.2: <c>search.sensitiveFiles</c> merges by union across layers, so a project can add patterns but never remove
/// default or user patterns (NFR16), not even with a <c>!</c> pattern, which is a settings error.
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

    private Settings Load() => SinkLoggers.UnloggedSettings.Load(Project, null, Xdg, Home, new StringWriter());

    [Fact]
    public void Layers_MergeByUnion_LowerFirst_DuplicatesDropped()
    {
        File.WriteAllText(UserFile, "{\"search\":{\"sensitiveFiles\":[\"*.secret\", \"*.secret\"]}}");
        File.WriteAllText(ProjectFile, "{\"search\":{\"sensitiveFiles\":[\"notes/*\", \"*.secret\"]}}");
        File.WriteAllText(LocalFile, "{\"search\":{\"sensitiveFiles\":[\"local/*\", \"notes/*\"]}}");

        var settings = Load();

        Assert.Equal([.. SearchSettings.DefaultSensitiveFiles, "*.secret", "notes/*", "local/*"], settings.Search!.SensitiveFiles);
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

        Assert.Equal([.. SearchSettings.DefaultSensitiveFiles, "*.secret"], Load().Search!.SensitiveFiles);

        // Nor with a negated pattern: a "!" pattern is a settings error.
        File.WriteAllText(LocalFile, "{\"search\":{\"sensitiveFiles\":[\"!*.secret\"]}}");
        var error = Assert.Throws<SettingsValidationException>(Load);
        Assert.Equal("search.sensitiveFiles", error.Key);
        Assert.Equal(LocalFile, error.FilePath);
    }
}
