using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The profile schema's rows at the CLI surface, through <see cref="ProgramHarness"/>: a new user's seeded file holds the
/// shipped profiles, <c>codeninja profiles defaults</c> prints them without reading settings, no profiles anywhere and the
/// old object form exit 2, and a <c>sub</c> profile never runs a root session (<c>--profile</c>, <c>defaultProfile</c>,
/// <c>--resume</c>). The provider is a fake client and the user folders are isolated, so no request leaves the process.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineProfileSchemaTests : IDisposable
{
    private const string SubRefusal = "profile 's' has type 'sub' and only runs sub-agents";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-cli-profile-schema-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly List<string?> _requests = [];

    private string Project => Path.Combine(_root, "project");
    private string UserRoot => Path.Combine(_root, "user");
    private string StateHome => Path.Combine(UserRoot, "state");
    private string ProjectSettings => Path.Combine(Project, ".codeninja", "settings.json");
    private string UserSettings => Path.Combine(UserRoot, "config", "codeninja", "settings.json");
    private string SessionFolder => SessionPaths.GetSessionFolder(Project, StateHome);

    public CommandLineProfileSchemaTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        CommandLineTests.DeleteBestEffort(_root);
    }

    // Runs Main; without a prompt (-p) the session is interactive, on a terminal that types "hi".
    private Task<ProgramHarness.Result> RunAsync(params string[] args) =>
        ProgramHarness.RunAsync(args, args.Contains("-p") || args.Contains("profiles") ? null : ["hi"],
            profile => new AnsweringClient(profile, _requests), userRoot: UserRoot);

    private void WriteUserSettings(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserSettings)!);
        File.WriteAllText(UserSettings, json);
    }

    private static string[] Lines(string output) => output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

    // Project settings with the main profile m, the default, and s of the given type, on a provider with s's key.
    private void WriteProjectSettings(string sType, string? defaultProfile = "m", string sKey = "k") =>
        File.WriteAllText(ProjectSettings, $$"""
            {
                {{(defaultProfile is null ? "" : $"\"defaultProfile\": \"{defaultProfile}\",")}}
                "providers": {
                    "acme": { "endpoint": "https://m.example.com", "apiKey": "k" },
                    "acme-s": { "endpoint": "https://s.example.com", "apiKey": "{{sKey}}" }
                },
                "profiles": [
                    { "name": "m", "type": "main", "provider": "acme", "model": "m-model" },
                    { "name": "s", "type": "{{sType}}", "provider": "acme-s", "model": "s-model" }
                ]
            }
            """);

    /// <summary>
    /// The I/O matrix's new-user row: with an empty user folder, <c>codeninja profiles</c> seeds the user file with the
    /// shipped profiles in order (GLM-5.3 first) and <c>agents.routing.policy</c> <c>balanced</c>, lists them in that
    /// order, and the seeded array is the one <c>codeninja profiles defaults</c> prints.
    /// </summary>
    [Fact]
    public async Task NewUser_ProfilesSeedsTheShippedProfiles_ListsThemInOrder_AndTheyAreTheDefaultsOutput()
    {
        string[] shipped = DefaultProfiles.Load().Select(p => p.Name).ToArray();

        var listing = await RunAsync("profiles");

        Assert.True(listing.ExitCode == 0, listing.Stderr);
        Assert.Equal([
            "GLM-5.3", "DeepSeek-V4.1-Flash-1214", "Kimi K3.1 Pro", "Mistral 5 Flash",
            "fireworks/qwen4-max", "chatgpt/gpt-6.3-astra", "Claude Haiku 5.5",
            "claude", "agy", "codex", "opencode"
        ], shipped);
        Assert.Equal(shipped.Select(name => $"  - {name}:"),
            Lines(listing.Stdout).Where(line => line.StartsWith("  - ", StringComparison.Ordinal)));
        var seeded = JsonNode.Parse(File.ReadAllText(UserSettings))!;
        Assert.Equal(shipped, seeded["profiles"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()));
        Assert.Equal("balanced", seeded["agents"]!["routing"]!["policy"]!.GetValue<string>());

        var defaults = await RunAsync("profiles", "defaults");

        Assert.True(defaults.ExitCode == 0, defaults.Stderr);
        Assert.True(JsonNode.DeepEquals(seeded["profiles"], JsonNode.Parse(defaults.Stdout)!["profiles"]),
            "the seeded profiles differ from 'codeninja profiles defaults'");
    }

    /// <summary>
    /// <c>codeninja profiles defaults</c> prints <c>{"profiles":[…]}</c> 2-space indented from the embedded file and reads
    /// no settings: an invalid user and project file change nothing, and a missing user file is not seeded.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProfilesDefaults_PrintsTheShippedProfiles_AndReadsNoSettings(bool invalidFiles)
    {
        if (invalidFiles)
        {
            WriteUserSettings("{ not json");
            File.WriteAllText(ProjectSettings, """{ "profiles": { "old": { "modelId": "m" } } }""");
        }

        var result = await RunAsync("profiles", "defaults");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal("", result.Stderr);
        var display = result.Stdout.ReplaceLineEndings("\n");
        Assert.StartsWith("{\n  \"profiles\": [\n    {\n      \"name\": \"GLM-5.3\",\n      \"type\": \"main\",\n", display);
        Assert.EndsWith("\n  ]\n}\n", display);
        Assert.Equal(DefaultProfiles.Json(), result.Stdout);
        Assert.Equal(invalidFiles, File.Exists(UserSettings));
        if (invalidFiles) Assert.Equal("{ not json", File.ReadAllText(UserSettings));
    }

    /// <summary>
    /// <c>codeninja providers defaults</c> prints <c>{"providers":{…}}</c> 2-space indented from the embedded file and reads
    /// no settings, like <c>profiles defaults</c>: invalid files change nothing, and a missing user file is not seeded.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProvidersDefaults_PrintsTheShippedDefinitions_AndReadsNoSettings(bool invalidFiles)
    {
        if (invalidFiles)
        {
            WriteUserSettings("{ not json");
            File.WriteAllText(ProjectSettings, """{ "providers": { "maxRepairs": 2 } }""");
        }

        var result = await RunAsync("providers", "defaults");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal("", result.Stderr);
        var display = result.Stdout.ReplaceLineEndings("\n");
        Assert.StartsWith("{\n  \"providers\": {\n    \"zhipu\": {\n", display);
        Assert.EndsWith("\n  }\n}\n", display);
        Assert.Equal(DefaultProviders.Json(), result.Stdout);
        Assert.Equal(invalidFiles, File.Exists(UserSettings));
    }

    /// <summary>
    /// The I/O matrix's no-profiles row: an existing user file without <c>profiles</c>, and no other layer with any, starts
    /// nothing; the one line names the user file and the defaults command, and the file is left as it is.
    /// </summary>
    [Theory]
    [InlineData("-p", "hi")]
    [InlineData("--profile", "GLM-5.3", "-p", "hi")]
    [InlineData("--resume")]
    public async Task NoProfilesAnywhere_Exits2_NamingTheUserFileAndTheDefaultsCommand(params string[] args)
    {
        const string userFile = """{ "tools": { "maxResultChars": 20000 } }""";
        WriteUserSettings(userFile);

        var result = await RunAsync(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("", result.Stdout);
        Assert.Equal(
            $"error: no model profiles are defined; add a \"profiles\" array to {UserSettings} ('codeninja profiles defaults' prints the shipped ones)",
            Assert.Single(Lines(result.Stderr), line => line.Length > 0));
        Assert.Empty(_requests);
        Assert.Equal(userFile, File.ReadAllText(UserSettings));
    }

    /// <summary>The I/O matrix's old-object-form row: a file with the object form exits 2 naming the file and <c>profiles</c>.</summary>
    [Theory]
    [InlineData(true, "-p", "hi")]
    [InlineData(false, "-p", "hi")]
    [InlineData(false, "profiles")]
    public async Task TheOldObjectForm_Exits2_NamingTheFileAndProfiles_AndPointingToTheReadme(bool inUserFile, params string[] args)
    {
        const string oldForm = """{ "profiles": { "mine": { "modelId": "m", "provider": { "endpoint": "https://e.example.com" } } } }""";
        if (inUserFile) WriteUserSettings(oldForm);
        else File.WriteAllText(ProjectSettings, oldForm);

        var result = await RunAsync(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("", result.Stdout);
        string line = Assert.Single(Lines(result.Stderr), l => l.Length > 0);
        Assert.Contains(inUserFile ? UserSettings : ProjectSettings, line);
        Assert.EndsWith("(key 'profiles')", line);
        Assert.Contains("array of objects, each with a 'name'", line);
        Assert.Contains("README.md", line);
        Assert.Empty(_requests);
    }

    /// <summary>The I/O matrix's invalid-element row at the CLI: exit 2 naming the file and <c>profiles[&lt;i&gt;].&lt;key&gt;</c>.</summary>
    [Theory]
    [InlineData("""{ "name": "cx", "type": "main", "provider": "codex" }""", "profiles[1].type")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "nowhere", "model": "m" }""", "profiles[1].provider")]
    [InlineData("""{ "name": "x", "type": "main", "provider": "acme", "model": "m", "endpoint": "https://e" }""", "profiles[1].endpoint")]
    public async Task AnInvalidElement_Exits2_NamingItsIndexedKey(string element, string key)
    {
        File.WriteAllText(ProjectSettings, $$"""
            { "providers": { "acme": { "endpoint": "https://m.example.com" } },
              "profiles": [ { "name": "m", "type": "main", "provider": "acme", "model": "m" }, {{element}} ] }
            """);

        var result = await RunAsync("-p", "hi");

        Assert.Equal(2, result.ExitCode);
        string line = Assert.Single(Lines(result.Stderr), l => l.Length > 0);
        Assert.Contains(ProjectSettings, line);
        Assert.EndsWith($"(key '{key}')", line);
        Assert.Empty(_requests);
    }

    /// <summary>
    /// Providers are checked once the layers are merged: a user-file profile may name a provider only the project defines,
    /// and a profile naming a provider no layer defines fails naming the file that holds it and its own index there, with
    /// the defined names.
    /// </summary>
    [Fact]
    public async Task AProfilesProvider_IsCheckedAfterTheMerge_NamingTheFileAndIndexThatDefineTheProfile()
    {
        WriteUserSettings("""
            { "profiles": [
              { "name": "u", "type": "main", "provider": "project-only", "model": "u-model" },
              { "name": "cx", "type": "sub", "provider": "codex" }
            ] }
            """);
        File.WriteAllText(ProjectSettings, """{ "providers": { "project-only": { "endpoint": "https://p.example.com", "apiKey": "k" } } }""");

        var listing = await RunAsync("profiles");

        Assert.True(listing.ExitCode == 0, listing.Stderr);
        Assert.Contains("      Endpoint: https://p.example.com", Lines(listing.Stdout));

        WriteUserSettings("""
            { "profiles": [
              { "name": "u", "type": "main", "provider": "project-only", "model": "u-model" },
              { "name": "lost", "type": "main", "provider": "nowhere", "model": "m" }
            ] }
            """);

        var result = await RunAsync("-p", "hi");

        Assert.Equal(2, result.ExitCode);
        string line = Assert.Single(Lines(result.Stderr), l => l.Length > 0);
        Assert.Contains(UserSettings, line);
        Assert.EndsWith("(key 'profiles[1].provider')", line);
        Assert.Contains("Unknown provider 'nowhere'; the defined providers are 'zhipu', 'deepseek', 'moonshot', 'openai', " +
                        "'openrouter', 'mistral', 'fireworks', 'anthropic', 'chatgpt', 'project-only', " +
                        "and the harnesses 'claude', 'agy', 'codex' or 'opencode'", line);
        Assert.Empty(_requests);
    }

    /// <summary>
    /// The I/O matrix's sub-as-root row at start: <c>--profile S</c> or <c>defaultProfile: S</c> for a <c>sub</c> profile
    /// runs no session, one-shot or interactive, and exits 2 with the one refusal line.
    /// </summary>
    [Theory]
    [InlineData(false, "--profile", "S", "-p", "hi")]
    [InlineData(false, "--profile", "s")]
    [InlineData(true, "-p", "hi")]
    [InlineData(true)]
    public async Task ASubProfile_AsTheStartProfile_Exits2_WithTheRefusal(bool viaDefaultProfile, params string[] args)
    {
        WriteProjectSettings("sub", viaDefaultProfile ? "s" : "m");

        var result = await RunAsync(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("", result.Stdout);
        Assert.Equal(SubRefusal, Assert.Single(Lines(result.Stderr), l => l.Length > 0));
        Assert.Empty(_requests);
        Assert.False(Directory.Exists(SessionFolder) && Directory.EnumerateFiles(SessionFolder, "*.jsonl").Any());
    }

    /// <summary>
    /// A <c>sub</c> profile whose key variable is unset is refused for being <c>sub</c>, not for the variable: the type is
    /// checked before the profile resolves, for <c>--profile</c> and <c>defaultProfile</c> alike.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASubProfileWithAnUnsetKey_AsTheStartProfile_GetsTheSubRefusal(bool viaDefaultProfile)
    {
        WriteProjectSettings("sub", viaDefaultProfile ? "s" : "m", "${CN_UNSET_" + Guid.NewGuid().ToString("N") + "}");

        var result = await RunAsync(viaDefaultProfile ? ["-p", "hi"] : ["--profile", "s", "-p", "hi"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(SubRefusal, Assert.Single(Lines(result.Stderr), l => l.Length > 0));
        Assert.Empty(_requests);
    }

    /// <summary>
    /// <c>codeninja profiles</c> with no profile in any layer lists none, exits 0, and prints the start error's hint, which
    /// names the user file and the defaults command.
    /// </summary>
    [Fact]
    public async Task ProfilesWithNoProfilesAnywhere_ListsNone_WithTheHint_AndExits0()
    {
        WriteUserSettings("""{ "tools": { "maxResultChars": 20000 } }""");

        var result = await RunAsync("profiles");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
        [
            "Available model profiles:",
            "  (No profiles configured)",
            $"no model profiles are defined; add a \"profiles\" array to {UserSettings} ('codeninja profiles defaults' prints the shipped ones)"
        ], Lines(result.Stdout).Where(line => line.Length > 0));
        Assert.Equal("", result.Stderr);
    }

    /// <summary>
    /// The I/O matrix's sub-as-root row at resume: a session recorded on <c>s</c> while it was <c>main</c> does not resume
    /// once <c>s</c> has type <c>sub</c>; the run exits 2 with the refusal and sends nothing. With <c>--profile m</c> the
    /// same session resumes on <c>m</c>.
    /// </summary>
    [Fact]
    public async Task ResumingASessionRecordedOnASubProfile_Exits2_WithTheRefusal_UnlessAnotherProfileIsGiven()
    {
        WriteProjectSettings("main", "s");
        var recorded = await RunAsync("-p", "hi");
        Assert.True(recorded.ExitCode == 0, recorded.Stderr);
        Assert.Equal(["s-model"], _requests);
        string id = SessionFiles.IdOf(SessionFiles.Single(SessionFolder));
        WriteProjectSettings("sub");

        var refused = await RunAsync("--resume", id, "-p", "again");

        Assert.Equal(2, refused.ExitCode);
        Assert.Contains(SubRefusal, refused.Stderr);
        Assert.Equal(["s-model"], _requests);

        var resumed = await RunAsync("--resume", id, "--profile", "m", "-p", "again");

        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        Assert.Equal(["s-model", "m-model"], _requests);
    }

    /// <summary>Records the model of every request and answers <c>ok</c>.</summary>
    private sealed class AnsweringClient(Profile profile, List<string?> requests) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            lock (requests) requests.Add(profile.Model);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
