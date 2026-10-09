using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// <c>agents.runners</c>: validation, the entry-by-entry merge across layers and its absence from the seeded file.
/// </summary>
public sealed class AgentsSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-agents-settings-").FullName;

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

    private static Settings Runners(params (string Name, string Runner)[] entries) =>
        new(Agents: new AgentsSettings(entries.ToDictionary(e => e.Name, e => e.Runner)));

    [Fact]
    public void RunnerValues_AreClaudeAgyAndCodeNinja()
    {
        Assert.Equal(["claude", "agy", "codeninja"], AgentsSettings.RunnerValues);
        Assert.Equal("*", AgentsSettings.AllTypes);
    }

    [Fact]
    public void RunnerValues_BesidesCodeNinja_AreExactlyTheExternalRunners()
    {
        Assert.Equal([ExternalRunner.Claude, ExternalRunner.Agy],
            AgentsSettings.RunnerValues.Where(v => v != AgentsSettings.CodeNinjaRunner));
        Assert.All(AgentsSettings.RunnerValues.Where(v => v != AgentsSettings.CodeNinjaRunner),
            v => Assert.True(ExternalRunner.IsKnown(v)));
        Assert.False(ExternalRunner.IsKnown(AgentsSettings.CodeNinjaRunner));
    }

    [Fact]
    public void Runners_LoadWithCaseSensitiveNames()
    {
        var settings = LoadFile("""{ "agents": { "runners": { "*": "claude", "reviewer": "agy", "Reviewer": "codeninja" } } }""");
        var runners = settings.Agents!.Runners!;
        Assert.Equal(3, runners.Count);
        Assert.Equal(("claude", "agy", "codeninja"), (runners["*"], runners["reviewer"], runners["Reviewer"]));
        Assert.False(runners.ContainsKey("REVIEWER"));
    }

    [Fact]
    public void EmptyAgentsAndRunners_Load()
    {
        Assert.Null(LoadFile("""{ "agents": {} }""").Agents!.Runners);
        Assert.Empty(LoadFile("""{ "agents": { "runners": {} } }""").Agents!.Runners!);
    }

    [Theory]
    [InlineData("\"codex\"")]
    [InlineData("\"Claude\"")]
    [InlineData("\" agy\"")]
    [InlineData("\"\"")]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("[\"claude\"]")]
    public void ARunnerOutsideTheThreeValues_IsAnErrorNamingTheEntry(string value)
    {
        var ex = Rejected($$"""{ "agents": { "runners": { "reviewer": "claude", "*": {{value}} } } }""");
        Assert.Equal("agents.runners.*", ex.Key);
        Assert.Contains("Error in settings file", ex.Message);
        Assert.Contains("Expected 'claude', 'agy' or 'codeninja' for key 'agents.runners.*'", ex.Message);
    }

    [Theory]
    [InlineData("\"claude\"")]
    [InlineData("[]")]
    [InlineData("null")]
    public void RunnersThatAreNotAnObject_IsAnError(string value)
    {
        Assert.Equal("agents.runners", Rejected($$"""{ "agents": { "runners": {{value}} } }""").Key);
    }

    [Fact]
    public void UnknownKeyUnderAgents_IsAnError()
    {
        Assert.Equal("agents.model", Rejected("""{ "agents": { "model": "fast" } }""").Key);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    public void AgentsThatIsNotAnObject_IsAnError(string value)
    {
        Assert.Equal("agents", Rejected($$"""{ "agents": {{value}} }""").Key);
    }

    [Fact]
    public void Merge_EntriesMergeByExactNameAndTheHigherEntryWins()
    {
        var lower = Runners(("*", "claude"), ("reviewer", "codeninja"), ("explore", "agy"));
        var higher = Runners(("reviewer", "agy"), ("Explore", "claude"));

        var merged = SettingsLoader.MergeSettings(lower, higher).Agents!.Runners!;

        Assert.Equal(4, merged.Count);
        Assert.Equal(("claude", "agy", "agy", "claude"),
            (merged["*"], merged["reviewer"], merged["explore"], merged["Explore"]));
        Assert.Equal(lower.Agents!.Runners, SettingsLoader.MergeSettings(lower, new Settings()).Agents!.Runners);
        Assert.Equal(lower.Agents.Runners, SettingsLoader.MergeSettings(lower, new Settings(Agents: new())).Agents!.Runners);
        Assert.Equal(higher.Agents!.Runners, SettingsLoader.MergeSettings(new Settings(Agents: new()), higher).Agents!.Runners);
        Assert.Null(SettingsLoader.MergeSettings(new Settings(), new Settings()).Agents);
    }

    [Fact]
    public void Layers_AProjectEntryJoinsTheUserEntries_AndTheLocalEntryWinsForItsName()
    {
        string project = Path.Combine(_root, "project");
        string xdg = Path.Combine(_root, "xdg");
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(xdg, "codeninja"));
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(xdg, "codeninja", "settings.json"), """{ "agents": { "runners": { "*": "claude" } } }""");
        File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), """{ "agents": { "runners": { "reviewer": "agy" } } }""");
        var runners = SettingsLoader.Load(project, null, xdg, home).Agents!.Runners!;
        Assert.Equal(2, runners.Count);
        Assert.Equal(("claude", "agy"), (runners["*"], runners["reviewer"]));

        File.WriteAllText(Path.Combine(project, ".codeninja", "settings.local.json"), """{ "agents": { "runners": { "reviewer": "codeninja" } } }""");
        runners = SettingsLoader.Load(project, null, xdg, home).Agents!.Runners!;
        Assert.Equal(("claude", "codeninja"), (runners["*"], runners["reviewer"]));
    }

    [Fact]
    public void SeededUserFile_LeavesAgentsUnwritten()
    {
        using var doc = JsonDocument.Parse(UserSettingsFile.DefaultContent());
        Assert.False(doc.RootElement.TryGetProperty("agents", out _));
    }
}
