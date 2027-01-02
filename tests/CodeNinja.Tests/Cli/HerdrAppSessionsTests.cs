using System.Text.Json.Nodes;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class HerdrAppSessionsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-herdr-history-").FullName;
    private readonly HermeticUserConfig _config;
    private string Project => Path.Combine(_root, "my checkout");
    private string Sessions => SessionPaths.GetSessionFolder(Project);

    public HerdrAppSessionsTests()
    {
        Directory.CreateDirectory(Project);
        _config = new HermeticUserConfig(_root);
    }

    public void Dispose()
    {
        _config.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private Task<ProgramHarness.Result> RunAsync(string folder) =>
        ProgramHarness.RunAsync(["integration", "sessions", "herdr-app", "--", folder], userRoot: _root, trustProject: false, trustAnswer: "trust\n");

    private async Task<JsonArray> QueryAsync(string folder, string project, bool trusted)
    {
        var result = await RunAsync(folder);
        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Empty(result.Stderr);
        var response = JsonNode.Parse(result.Stdout)!.AsObject();
        Assert.Equal(1, (int)response["version"]!);
        Assert.Equal(ProjectTrust.Canonical(project), (string?)response["project"]);
        Assert.Equal(trusted, (bool)response["trusted"]!);
        Assert.Equal(["project", "sessions", "trusted", "version"], response.Select(pair => pair.Key).Order(StringComparer.Ordinal));
        return response["sessions"]!.AsArray();
    }

    private static string Save(string folder, string id, int minute = 0)
    {
        Directory.CreateDirectory(folder);
        var path = SessionStore.PathFor(folder, id);
        File.WriteAllText(path, "private prompt, not valid JSON");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 2, 3, minute, 0, DateTimeKind.Utc));
        return path;
    }

    [Fact]
    public async Task NestedFolderIncludesFirstClosedSessionWithoutLoadingSettingsOrOtherProjects()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".git"));
        var nested = Directory.CreateDirectory(Path.Combine(Project, "src", "--help")).FullName;
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), "not valid JSON");
        ProjectTrust.Set(Project, true);
        var id = Guid.NewGuid().ToString();
        Save(Sessions, id);
        Save(Sessions + ".restricted", Guid.NewGuid().ToString(), 1);
        var other = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName; // ProgramHarness's default CODENINJA_PROJECT_ROOT
        ProjectTrust.Set(other, true);
        Save(SessionPaths.GetSessionFolder(other), Guid.NewGuid().ToString(), 2);

        var entry = Assert.Single(await QueryAsync(nested, Project, trusted: true));
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["id"] = id, ["modified"] = "2026-01-02T03:00:00.0000000Z" }, entry));
        Assert.False(File.Exists(_config.UserSettingsPath));
    }

    [Fact]
    public async Task NoSavedGrantDoesNotPromptOrRevealHistoryEvenWithTrustedParent()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".git"));
        ProjectTrust.Set(Project, true);
        var child = Directory.CreateDirectory(Path.Combine(Project, "child")).FullName;
        File.WriteAllText(Path.Combine(child, ".git"), "gitdir: ../.git");
        var folder = SessionPaths.GetSessionFolder(child);
        Save(folder, Guid.NewGuid().ToString());
        Save(folder + ".restricted", Guid.NewGuid().ToString());

        Assert.Empty(await QueryAsync(child, child, trusted: false));
        Assert.False(ProjectTrust.IsGranted(child));
        Assert.False(File.Exists(_config.UserSettingsPath));
    }

    [Fact]
    public async Task ReturnsTenNewestCanonicalRootIdsAfterFiltering()
    {
        ProjectTrust.Set(Project, true);
        var ids = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid().ToString()).ToArray();
        for (var i = 0; i < ids.Length; i++) Save(Sessions, ids[i], i);
        Save(Sessions, ids[0] + ".1", 30);
        Save(Sessions, "invalid", 30);
        for (var i = 0; i < 21; i++) Save(Sessions, Guid.NewGuid().ToString("N"), 30);

        var sessions = await QueryAsync(Project, Project, trusted: true);
        Assert.Equal(ids.Reverse().Take(10), sessions.Select(entry => entry!["id"]!.GetValue<string>()));
    }

    [Fact]
    public void SkipsFilesRemovedBetweenListingAndFiltering()
    {
        var older = Save(Sessions, Guid.NewGuid().ToString());
        var removed = Save(Sessions, Guid.NewGuid().ToString(), 1);
        var newer = Save(Sessions, Guid.NewGuid().ToString(), 2);
        var listed = SessionStore.ListRecent(Sessions, null, int.MaxValue);

        File.Delete(removed);
        Assert.Equal([newer, older], HerdrAppSessions.FilterRecent(listed).Select(file => file.FilePath));

        Directory.Delete(Sessions, recursive: true);
        Assert.Empty(HerdrAppSessions.FilterRecent(listed));
    }

    [SymlinkFact]
    public async Task ResolvesPlainFolderAliasButSkipsLinkedFilesAndLinkedSessionDirectory()
    {
        ProjectTrust.Set(Project, true);
        var alias = Directory.CreateSymbolicLink(Path.Combine(_root, "alias"), Project).FullName;
        var id = Guid.NewGuid().ToString();
        var path = Save(Sessions, id);
        File.CreateSymbolicLink(SessionStore.PathFor(Sessions, Guid.NewGuid().ToString()), path);
        var entry = Assert.Single(await QueryAsync(alias, Project, trusted: true));
        Assert.Equal(id, (string?)entry!["id"]);

        var moved = Path.Combine(_root, "moved");
        Directory.Move(Sessions, moved);
        Directory.CreateSymbolicLink(Sessions, moved);
        Assert.Empty(await QueryAsync(alias, Project, trusted: true));
    }

    [Fact]
    public async Task RejectsRelativeOrMissingFolderWithoutCreatingState()
    {
        foreach (var folder in new[] { ".", "--help", Path.Combine(Project, "missing") })
        {
            var result = await RunAsync(folder);
            Assert.Equal(2, result.ExitCode);
            Assert.Empty(result.Stdout);
        }
        Assert.False(Directory.Exists(_config.StateHome));
    }
}
