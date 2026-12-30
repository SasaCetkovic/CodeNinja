using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using Xunit;

namespace CodeNinja.Tests.Config;

/// <summary>
/// Settings precedence (flags over local over project over user over defaults) and the merge rules between layers:
/// objects merge key by key by presence, lists replace (except the joined ones), a profile replaces as a whole by name in
/// its place, and named maps merge by name.
/// </summary>
public class SettingsPrecedenceAndMergeTests
{
    [Fact]
    public void MergeSettings_AppliesPrecedence_FlagsOverLocalOverProjectOverUserOverDefaults()
    {
        // Setup a temporary directory with layered settings files
        string tempDir = Path.Combine(Path.GetTempPath(), "codeninja_test_" + Guid.NewGuid().ToString("N"));
        string xdgDir = Path.Combine(tempDir, "xdg");
        string projectDir = Path.Combine(tempDir, "project");
        string homeDir = Path.Combine(tempDir, "home");

        Directory.CreateDirectory(Path.Combine(xdgDir, "codeninja"));
        Directory.CreateDirectory(Path.Combine(projectDir, ".codeninja"));

        try
        {
            // User XDG settings
            string userSettingsFile = Path.Combine(xdgDir, "codeninja", "settings.json");
            File.WriteAllText(userSettingsFile, """
            {
                "defaultProfile": "user-profile",
                "tools": {
                    "maxResultChars": 20000
                },
                "search": {
                    "respectIgnore": true
                }
            }
            """);

            // Project settings (.codeninja/settings.json)
            string projectSettingsFile = Path.Combine(projectDir, ".codeninja", "settings.json");
            File.WriteAllText(projectSettingsFile, """
            {
                "defaultProfile": "project-profile",
                "tools": {
                    "maxResultChars": 30000
                }
            }
            """);

            // Project local settings (.codeninja/settings.local.json)
            string localSettingsFile = Path.Combine(projectDir, ".codeninja", "settings.local.json");
            File.WriteAllText(localSettingsFile, """
            {
                "defaultProfile": "local-profile"
            }
            """);

            // 1. Without flags: local-profile wins, tools.maxResultChars comes from project (30000), search.respectIgnore comes from user (true)
            var loaded = SinkLoggers.UnloggedSettings.Load(projectDir, null, xdgDir, userHomeOverride: homeDir);
            Assert.Equal("local-profile", loaded.DefaultProfile);
            Assert.Equal(30000, loaded.Tools?.MaxResultChars);
            Assert.True(loaded.Search?.RespectIgnore);

            // 2. With CLI flag override: flags win
            var cliOverrides = new Settings(DefaultProfile: "cli-flag-profile");
            var loadedWithFlags = SinkLoggers.UnloggedSettings.Load(projectDir, cliOverrides, xdgDir, userHomeOverride: homeDir);
            Assert.Equal("cli-flag-profile", loadedWithFlags.DefaultProfile);
            Assert.Equal(30000, loadedWithFlags.Tools?.MaxResultChars);
            Assert.True(loadedWithFlags.Search?.RespectIgnore);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void DifferentServersClaimingTheSameExtensionInDifferentLayers_NameTheConflictingFile()
    {
        var root = Directory.CreateTempSubdirectory("cn-lsp-layers-");
        try
        {
            var project = root.CreateSubdirectory("project").FullName;
            var settings = Directory.CreateDirectory(Path.Combine(project, ".codeninja")).FullName;
            var local = Path.Combine(settings, "settings.local.json");
            File.WriteAllText(Path.Combine(settings, "settings.json"), """{"lsp":{"servers":{"a":{"command":"first","languageIds":{".x":"one"}}}}}""");
            File.WriteAllText(local, """{"lsp":{"servers":{"b":{"command":"second","languageIds":{".X":"two"}}}}}""");

            var ex = Assert.Throws<SettingsValidationException>(() =>
                SinkLoggers.UnloggedSettings.Load(project, null, root.FullName, root.FullName, TextWriter.Null));
            Assert.Equal(local, ex.FilePath);
            Assert.Equal("lsp.servers.b.languageIds", ex.Key);
            Assert.Contains("'a'", ex.Reason);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void LspConflicts_NameTheWinningOverride_NotTheLastSlotInTheMergedMap()
    {
        var root = Directory.CreateTempSubdirectory("cn-lsp-overrides-");
        try
        {
            var user = Path.Combine(root.CreateSubdirectory("codeninja").FullName, "settings.json");
            var project = root.CreateSubdirectory("project").FullName;
            var settings = Directory.CreateDirectory(Path.Combine(project, ".codeninja")).FullName;
            var shared = Path.Combine(settings, "settings.json");
            var local = Path.Combine(settings, "settings.local.jsonc");

            Settings Load(Settings? cli = null) => SinkLoggers.UnloggedSettings.Load(project, cli, root.FullName, root.FullName, TextWriter.Null);

            void AssertConflict(string path, string id, string owner, Settings? cli = null)
            {
                var ex = Assert.Throws<SettingsValidationException>(() => Load(cli));
                Assert.Equal(path, ex.FilePath);
                Assert.Equal($"lsp.servers.{id}.languageIds", ex.Key);
                Assert.Contains($"'{owner}'", ex.Reason);
            }

            File.WriteAllText(user, """
                {"lsp":{"servers":{
                  "A":{"command":"first","languageIds":{".x":"one"}},
                  "B":{"command":"second","languageIds":{".y":"two"}}
                }}}
                """);
            File.WriteAllText(shared, """{"lsp":{"servers":{"a":{"command":"project","languageIds":{".Y":"one"}}}}}""");
            AssertConflict(shared, "a", "B");

            File.WriteAllText(local, """{"lsp":{"servers":{"b":{"command":"local","languageIds":{".y":"two"}}}}}""");
            AssertConflict(local, "b", "a");

            var cli = new Settings(Lsp: new LspSettings(new() { ["a"] = new("cli", LanguageIds: new() { [".Y"] = "one" }) }));
            AssertConflict("CLI overrides", "a", "b", cli);

            // A later override can resolve the conflict by taking over the now unused .x mapping.
            File.WriteAllText(local, """{"lsp":{"servers":{"b":{"command":"local","languageIds":{".x":"two"}}}}}""");
            Assert.Equal(["A", "B"], Load().Lsp!.Servers!.Keys);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Agy_EffectiveDefaultsApplyOnlyToUnsetKeys()
    {
        var defaults = new AgyRunnerSettings();
        Assert.False(defaults.EffectiveInteractive);
        Assert.Equal(30, defaults.EffectiveIdleMinutes);

        var user = new Settings(Agents: new AgentsSettings(Agy: new AgyRunnerSettings(Interactive: true)));
        var project = new Settings(Agents: new AgentsSettings(Agy: new AgyRunnerSettings(IdleMinutes: 1)));
        var merged = SettingsLoader.MergeSettings(user, project);
        Assert.True(merged.Agents?.Agy?.EffectiveInteractive);
        Assert.Equal(1, merged.Agents?.Agy?.EffectiveIdleMinutes);
    }

    [Fact]
    public void MergeSettings_ProfileReplacesAsAWholeByName_InPlace()
    {
        var shipped = TestProfiles.ShippedSettings();
        var originalGlm = shipped.ProfileNamed("GLM 5.4");
        Assert.NotNull(originalGlm.EditFormat);
        Assert.NotNull(originalGlm.PromptVariant);

        // A custom override redefining GLM 5.4 with only a model and a custom endpoint.
        var customGlm = new Profile("GLM 5.4", Provider: "mine", Model: "custom-glm-model", Endpoint: "https://custom.endpoint/v1",
            ApiKey: "custom-key");

        var merged = SettingsLoader.MergeSettings(shipped, new Settings(Profiles: [customGlm]));

        // GLM 5.4 is replaced as a whole (AD-13), not merged field by field, and keeps its place.
        Assert.Same(customGlm, merged.Profiles![0]);
        Assert.Null(merged.Profiles[0].EditFormat);
        Assert.Null(merged.Profiles[0].PromptVariant);
        Assert.Equal(shipped.Profiles!.Select(p => p.Name), merged.Profiles.Select(p => p.Name));
    }

    private static Settings ProfileSettings(params (string Name, string Model)[] profiles) =>
        new(Profiles: [.. profiles.Select(p => new Profile(p.Name, Provider: "zhipu", Model: p.Model))]);

    // DW-177: a case-only override takes the higher tier's spelling as well as its value.
    [Fact]
    public void MergeSettings_CaseOnlyProfileOverride_KeepsTheHigherTiersSpelling()
    {
        var merged = SettingsLoader.MergeSettings(
            ProfileSettings(("Kimi K3", "lower")),
            ProfileSettings(("KIMI K3", "higher")));

        var entry = Assert.Single(merged.Profiles!);
        Assert.Equal("KIMI K3", entry.Name);
        Assert.Equal("higher", entry.Model);
        Assert.Equal("higher", merged.ProfileNamed("kimi k3").Model);
        Assert.Equal("higher", merged.ProfileNamed("Kimi K3").Model);
    }

    /// <summary>
    /// The I/O matrix's layers row: user <c>[a, b]</c> and project <c>[b', c]</c> merge to <c>a, b', c</c>, the replaced
    /// profile in its place and the new one appended in the higher layer's order.
    /// </summary>
    [Fact]
    public void Load_MergesProfileArraysByName_HigherReplacingInPlace_AndAppendingNewNames()
    {
        var root = Directory.CreateTempSubdirectory("cn-merge-profiles-").FullName;
        var project = Path.Combine(root, "project");
        var xdg = Path.Combine(root, "xdg");
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(xdg, "codeninja"));
        try
        {
            File.WriteAllText(Path.Combine(xdg, "codeninja", "settings.json"), """
                {"profiles":[
                  {"name":"a","type":"main","provider":"zhipu","model":"a-model"},
                  {"name":"b","type":"main","provider":"zhipu","model":"b-user","effort":"high"}
                ]}
                """);
            File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), """
                {"profiles":[
                  {"name":"B","type":"sub","provider":"deepseek","model":"b-project"},
                  {"name":"c","type":"main","provider":"moonshot","model":"c-model"}
                ]}
                """);

            var merged = SinkLoggers.UnloggedSettings.Load(project, null, xdg, Path.Combine(root, "home"), TextWriter.Null);

            Assert.Equal(["a", "B", "c"], merged.Profiles!.Select(p => p.Name));
            var replaced = merged.Profiles![1];
            Assert.Equal(("sub", "deepseek", "b-project", (string?)null), (replaced.Type, replaced.Provider, replaced.Model, replaced.Effort));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static readonly JsonSerializerOptions WithoutNulls = new(TestJson.Options) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    // A user file (lower) and a project file (higher); the merged value at a dotted path of the loaded settings, unset
    // keys left out.
    public static TheoryData<string, string, string, string> MergeCases => new()
    {
        // An empty or partial higher object keeps the lower values.
        { """{"codeIntel":{"repoMapTokens":2048}}""", """{"CODEINTEL":{}}""", "codeIntel.repoMapTokens", "2048" },
        { """{"search":{"respectIgnore":true}}""", """{"search":{}}""", "search.respectIgnore", "true" },
        { """{"jev":{"preview":true,"timeout":5,"model":"m"}}""", """{"jev":{}}""", "jev.timeout", "5" },
        { """{"jev":{"subagent":{"route":{"enabled":false}}}}""", """{"jev":{"subagent":{"route":{"threshold":0.8}}}}""", "jev.subagent.route", """{"enabled":false,"threshold":0.8}""" },
        { """{"claude":{"skills":false}}""", """{"claude":{"agents":false}}""", "claude", """{"hooks":true,"skills":false,"agents":false}""" },
        { """{"hooks":{"askDefault":"deny","maxStopContinuations":5}}""", """{"hooks":{"preToolUse":[]}}""", "hooks.askDefault", "\"deny\"" },
        { """{"handoff":{"testCommands":["pytest","tox"]}}""", """{"handoff":{}}""", "handoff.testCommands", """["pytest","tox"]""" },
        { """{"editor":{"variable":"VISUAL"}}""", """{"editor":{}}""", "editor.variable", "\"VISUAL\"" },
        { """{"tmux":{"enabled":true}}""", """{"tmux":{}}""", "tmux.enabled", "true" },
        { """{"tmux":{"enabled":true}}""", """{"editor":{"variable":"VISUAL"}}""", "tmux.enabled", "true" },
        { """{"tmux":{"statusPane":true}}""", """{"tmux":{"enabled":true}}""", "tmux", """{"enabled":true,"statusPane":true}""" },
        { """{"tmux":{"enabled":true}}""", """{"tmux":{"statusPane":true}}""", "tmux", """{"enabled":true,"statusPane":true}""" },
        { """{"chat":{"maxMessages":50,"maxWakeRuns":3}}""", """{"chat":{"maxWakeRuns":0}}""", "chat", """{"maxMessages":50,"maxWakeRuns":0}""" },
        // An explicit false or 0 overrides the lower value.
        { """{"search":{"respectIgnore":true}}""", """{"search":{"respectIgnore":false}}""", "search.respectIgnore", "false" },
        { """{"jev":{"preview":true}}""", """{"jev":{"preview":false}}""", "jev.preview", "false" },
        { """{"codeIntel":{"repoMapTokens":2048}}""", """{"codeIntel":{"repoMapTokens":0}}""", "codeIntel.repoMapTokens", "0" },
        { """{"tools":{"maxRepairs":4}}""", """{"tools":{"maxRepairs":0}}""", "tools.maxRepairs", "0" },
        { """{"tools":{"maxRepairs":4}}""", """{"tools":{"maxIterations":9}}""", "tools.maxRepairs", "4" },
        { """{"tools":{"read":{"maxFullChars":200000}}}""", """{"tools":{"read":{}}}""", "tools.read.maxFullChars", "200000" },
        { """{"tools":{"read":{"maxFullChars":200000}}}""", """{"tools":{"maxRepairs":1}}""", "tools.read.maxFullChars", "200000" },
        { """{"tools":{"read":{"maxFullChars":200000}}}""", """{"tools":{"read":{"maxFullChars":50000}}}""", "tools.read.maxFullChars", "50000" },
        { """{"hooks":{"maxStopContinuations":5}}""", """{"hooks":{"maxStopContinuations":0}}""", "hooks.maxStopContinuations", "0" },
        { """{"tmux":{"enabled":true}}""", """{"tmux":{"enabled":false}}""", "tmux.enabled", "false" },
        { """{"tmux":{"enabled":false}}""", """{"tmux":{"enabled":true}}""", "tmux.enabled", "true" },
        { """{"tmux":{"statusPane":true}}""", """{"tmux":{"statusPane":false}}""", "tmux.statusPane", "false" },
        { """{"tmux":{"statusPane":false}}""", """{"tmux":{"statusPane":true}}""", "tmux.statusPane", "true" },
        { """{"herdr":{"enabled":true}}""", """{"herdr":{"enabled":false}}""", "herdr.enabled", "false" },
        { """{"herdr":{"enabled":false}}""", """{"herdr":{}}""", "herdr.enabled", "false" },
        { """{"herdr":{"enabled":true,"metadata":true}}""", """{"herdr":{"panes":true}}""", "herdr", """{"enabled":true,"metadata":true,"panes":true}""" },
        { """{"herdr":{"metadata":true,"panes":true}}""", """{"herdr":{"metadata":false}}""", "herdr", """{"metadata":false,"panes":true}""" },
        // A set scalar replaces the lower one.
        { """{"editor":{"variable":"VISUAL"}}""", """{"editor":{"variable":"EDITOR"}}""", "editor.variable", "\"EDITOR\"" },
        // Lists replace the lower list.
        { """{"handoff":{"testCommands":["pytest","tox"]}}""", """{"handoff":{"testCommands":["make check"]}}""", "handoff.testCommands", """["make check"]""" },
        { """{"tools":{"bash":{"timeout":30,"readOnlyPrefixes":["git log","ls"]}}}""", """{"tools":{"bash":{"readOnlyPrefixes":["cat"]}}}""", "tools.bash", """{"timeout":30,"readOnlyPrefixes":["cat"]}""" },
        // Named maps merge entry by entry, agents.runners by exact name, the higher entry winning.
        { """{"agents":{"runners":{"*":"claude","reviewer":"codeninja","explore":"agy"}}}""", """{"agents":{"runners":{"reviewer":"agy","Explore":"claude"}}}""", "agents.runners", """{"*":"claude","reviewer":"agy","explore":"agy","Explore":"claude"}""" },
        // agents.routing: the policy is a scalar, and the denied providers of every layer are joined, so a project cannot
        // remove a user entry (the I/O matrix's denied-providers row).
        { """{"agents":{"routing":{"deniedProviders":["fireworks"]}}}""", """{"agents":{"routing":{"deniedProviders":["anthropic"]}}}""", "agents.routing.deniedProviders", """["fireworks","anthropic"]""" },
        { """{"agents":{"routing":{"deniedProviders":["fireworks"],"policy":"economy"}}}""", """{"agents":{"routing":{"policy":"quality-first","deniedProviders":[]}}}""", "agents.routing", """{"policy":"quality-first","deniedProviders":["fireworks"]}""" },
        { """{"agents":{"routing":{"policy":"economy"}}}""", """{"agents":{"runners":{"*":"codex"}}}""", "agents", """{"runners":{"*":"codex"},"routing":{"policy":"economy"}}""" },
        // agents.claude: scalars, key by key; a project layer may set them.
        { """{"agents":{"claude":{"interactive":true,"idleMinutes":10}}}""", """{"agents":{"claude":{"idleMinutes":5}}}""", "agents.claude", """{"interactive":true,"idleMinutes":5}""" },
        { """{"agents":{"claude":{"interactive":true}}}""", """{"agents":{"claude":{"interactive":false}}}""", "agents.claude.interactive", "false" },
        { """{"agents":{"routing":{"policy":"economy"}}}""", """{"agents":{"claude":{"interactive":true}}}""", "agents", """{"routing":{"policy":"economy"},"claude":{"interactive":true}}""" },
        // agents.agy merges the same way, independently of agents.claude.
        { """{"agents":{"agy":{"interactive":true,"idleMinutes":10}}}""", """{"agents":{"agy":{"idleMinutes":5}}}""", "agents.agy", """{"interactive":true,"idleMinutes":5}""" },
        { """{"agents":{"agy":{"interactive":true,"idleMinutes":10}}}""", """{"agents":{"agy":{"interactive":false}}}""", "agents.agy", """{"interactive":false,"idleMinutes":10}""" },
        { """{"agents":{"claude":{"idleMinutes":8}}}""", """{"agents":{"agy":{"interactive":true}}}""", "agents", """{"claude":{"idleMinutes":8},"agy":{"interactive":true}}""" },
        // agents.questions: scalars, key by key; a project layer may set them.
        { """{"agents":{"questions":{"timeoutMinutes":10,"maxPerWindow":5}}}""", """{"agents":{"questions":{"maxPerWindow":0}}}""", "agents.questions", """{"timeoutMinutes":10,"maxPerWindow":0}""" },
        { """{"agents":{"claude":{"interactive":true}}}""", """{"agents":{"questions":{"timeoutMinutes":2}}}""", "agents", """{"claude":{"interactive":true},"questions":{"timeoutMinutes":2}}""" },
        // The startup dialog points each merge their keys by presence.
        { """{"jev":{"claude":{"dialog":{"threshold":0.9,"enabled":false}}}}""", """{"jev":{"claude":{"dialog":{"threshold":0.8}}}}""", "jev.claude.dialog", """{"threshold":0.8,"enabled":false}""" },
        { """{"jev":{"agy":{"dialog":{"threshold":0.9,"enabled":false}}}}""", """{"jev":{"agy":{"dialog":{"threshold":0.8}}}}""", "jev.agy.dialog", """{"threshold":0.8,"enabled":false}""" },
        // jev.input: two points, each merged key by key, and a layer that sets one keeps the other's.
        { """{"jev":{"input":{"escalate":{"threshold":0.9,"enabled":false},"reply":{"threshold":0.6}}}}""", """{"jev":{"input":{"escalate":{"threshold":0.8}}}}""", "jev.input", """{"escalate":{"threshold":0.8,"enabled":false},"reply":{"threshold":0.6}}""" },
        { """{"jev":{"input":{"reply":{"enabled":false}}}}""", """{"jev":{"input":{"reply":{"threshold":0.75}}}}""", "jev.input.reply", """{"threshold":0.75,"enabled":false}""" },
        { """{"mcp":{"servers":{"a":{"command":"user"},"b":{"command":"b"}}}}""", """{"mcp":{"servers":{"A":{"url":"http://project"}}}}""", "mcp.servers", """{"a":{"url":"http://project"},"b":{"command":"b"}}""" },
        { """{"lsp":{"timeout":30,"servers":{"go":{"command":"user","args":["-v"]},"rust":{"command":"ra"}}}}""", """{"lsp":{"servers":{"GO":{"command":"project"}}}}""", "lsp", """{"servers":{"go":{"command":"project"},"rust":{"command":"ra"}},"timeout":30}""" },
        { """{"lsp":{"servers":{"clangd":{"command":"old","languageIds":{".c":"c"},"rootMarkers":["Makefile"]}}}}""", """{"lsp":{"servers":{"ClangD":{"command":"new","languageIds":{".h":"cpp"}}}}}""", "lsp.servers.clangd", """{"command":"new","languageIds":{".h":"cpp"}}""" },
        // providers: a definition replaces the lower one of the same name whole, names matched exactly, over the shipped ones.
        { """{"providers":{"acme":{"endpoint":"https://user","apiKey":"${U}"},"b":{"endpoint":"https://b"}}}""", """{"providers":{"acme":{"endpoint":"https://project"},"Acme":{"protocol":"anthropic"}}}""", "providers.acme", """{"endpoint":"https://project"}""" },
        { """{"providers":{"acme":{"endpoint":"https://user"}}}""", """{"providers":{"Acme":{"protocol":"anthropic"}}}""", "providers.acme", """{"endpoint":"https://user"}""" },
        { """{"providers":{"fireworks":{"endpoint":"https://eu.fireworks.example/v1","apiKey":"${FW_EU}"}}}""", """{}""", "providers.fireworks", """{"endpoint":"https://eu.fireworks.example/v1","apiKey":"${FW_EU}"}""" },
        { """{"providers":{"acme":{"endpoint":"https://user"}}}""", """{"providers":{}}""", "providers.zhipu", """{"endpoint":"https://open.bigmodel.cn/api/paas/v4/","apiKey":"${ZHIPU_API_KEY}","protocol":"chat-completions"}""" },
    };

    [Theory]
    [MemberData(nameof(MergeCases))]
    public void MergeSettings_HigherLayer_MergesByPresence_ListsReplace_AndNamedMapsMergeByName(string lower, string higher,
        string path, string expected)
    {
        var root = Directory.CreateTempSubdirectory("cn-merge-settings-").FullName;
        var project = Path.Combine(root, "project");
        var xdg = Path.Combine(root, "xdg");
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(xdg, "codeninja"));
        try
        {
            File.WriteAllText(Path.Combine(xdg, "codeninja", "settings.json"), lower);
            File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), higher);

            var merged = SinkLoggers.UnloggedSettings.Load(project, null, xdg, Path.Combine(root, "home"), TextWriter.Null);

            JsonNode? actual = JsonNode.Parse(JsonSerializer.Serialize(merged, WithoutNulls));
            foreach (string key in path.Split('.')) actual = actual?[key];
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"{path} is {actual?.ToJsonString()}");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
