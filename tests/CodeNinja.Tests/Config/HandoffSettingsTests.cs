using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// FR27 settings: <c>handoff.testCommands</c> validation, list-replacing merge across layers and the seeded default.
/// </summary>
public sealed class HandoffSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-handoff-settings-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string json)
    {
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        return path;
    }

    private Settings LoadFile(string json) => SettingsLoader.LoadAndValidateSettingsFile(Write(json));

    private SettingsValidationException Rejected(string json) =>
        Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(Write(json)));

    [Fact]
    public void DefaultTestCommands_AreTheDocumentedFive()
    {
        Assert.Equal(["dotnet test", "npm test", "pytest", "go test", "cargo test"], HandoffSettings.DefaultTestCommands);
    }

    [Fact]
    public void TestCommands_ArrayOfStrings_Loads()
    {
        var settings = LoadFile("""{ "handoff": { "testCommands": ["make check", "just test"] } }""");
        Assert.Equal(["make check", "just test"], settings.Handoff!.TestCommands);
    }

    [Fact]
    public void TestCommands_EmptyArray_Loads()
    {
        Assert.Empty(LoadFile("""{ "handoff": { "testCommands": [] } }""").Handoff!.TestCommands!);
    }

    [Theory]
    [InlineData("\"make check\"")]
    [InlineData("[\"\"]")]
    [InlineData("[\"  \"]")]
    [InlineData("[1]")]
    [InlineData("[null]")]
    [InlineData("null")]
    [InlineData("{}")]
    public void TestCommands_NotAnArrayOfNonEmptyStrings_IsAnErrorNamingTheKey(string value)
    {
        var ex = Rejected($$"""{ "handoff": { "testCommands": {{value}} } }""");
        Assert.Equal("handoff.testCommands", ex.Key);
        Assert.Contains("(key 'handoff.testCommands')", ex.Message);
    }

    [Fact]
    public void UnknownKeyUnderHandoff_IsAnError()
    {
        Assert.Equal("handoff.maxHandoffs", Rejected("""{ "handoff": { "maxHandoffs": 3 } }""").Key);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    public void HandoffThatIsNotAnObject_IsAnError(string value)
    {
        Assert.Equal("handoff", Rejected($$"""{ "handoff": {{value}} }""").Key);
    }

    [Fact]
    public void Merge_AHigherListReplacesTheLowerOne()
    {
        var lower = new Settings(Handoff: new HandoffSettings(["dotnet test", "npm test"]));

        Assert.Equal(["make check"],
            SettingsLoader.MergeSettings(lower, new Settings(Handoff: new HandoffSettings(["make check"]))).Handoff!.TestCommands);
        Assert.Equal(["dotnet test", "npm test"],
            SettingsLoader.MergeSettings(lower, new Settings(Handoff: new HandoffSettings())).Handoff!.TestCommands);
        Assert.Equal(["dotnet test", "npm test"], SettingsLoader.MergeSettings(lower, new Settings()).Handoff!.TestCommands);
        Assert.Null(SettingsLoader.MergeSettings(new Settings(), new Settings()).Handoff);
    }

    [Fact]
    public void Layers_AProjectListReplacesTheUserList()
    {
        string project = Path.Combine(_root, "project");
        string xdg = Path.Combine(_root, "xdg");
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(xdg, "codeninja"));
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(xdg, "codeninja", "settings.json"), """{ "handoff": { "testCommands": ["pytest", "tox"] } }""");
        File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), """{ "handoff": {} }""");
        Assert.Equal(["pytest", "tox"], SettingsLoader.Load(project, null, xdg, home).Handoff!.TestCommands);

        File.WriteAllText(Path.Combine(project, ".codeninja", "settings.local.json"), """{ "handoff": { "testCommands": ["make check"] } }""");
        Assert.Equal(["make check"], SettingsLoader.Load(project, null, xdg, home).Handoff!.TestCommands);
    }

    [Fact]
    public void SeededUserFile_SpellsOutTheDefaultList()
    {
        using var doc = JsonDocument.Parse(UserSettingsFile.DefaultContent());
        var commands = doc.RootElement.GetProperty("handoff").GetProperty("testCommands").EnumerateArray()
            .Select(item => item.GetString()!).ToList();
        Assert.Equal(HandoffSettings.DefaultTestCommands, commands);
    }
}
