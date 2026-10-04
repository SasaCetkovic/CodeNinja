using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

public class SettingsPrecedenceAndMergeTests
{
    [Theory]
    [InlineData("{\"codeIntel\":{},\"CODEINTEL\":{\"repoMapTokens\":0}}", 0)]
    [InlineData("{\"codeIntel\":{\"repoMapTokens\":0},\"CODEINTEL\":{}}", 4096)]
    public void DuplicateCodeIntelKeysUseTheLastEffectiveObject(string json, int expectedBudget)
    {
        var root = Directory.CreateTempSubdirectory("cn-map-settings-").FullName;
        try
        {
            var path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, json);
            var higher = SettingsLoader.LoadAndValidateSettingsFile(path);
            var merged = SettingsLoader.MergeSettings(new Settings(CodeIntel: new(4096)), higher);
            Assert.Equal(expectedBudget, merged.CodeIntel!.RepoMapTokens);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    [InlineData(4096)]
    public void EmptyCodeIntelObjectDoesNotReplaceAnExplicitLowerBudget(int budget)
    {
        var root = Directory.CreateTempSubdirectory("cn-map-settings-").FullName;
        var project = Path.Combine(root, "project");
        var xdg = Path.Combine(root, "xdg");
        var home = Path.Combine(root, "home");
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(xdg, "codeninja"));
        try
        {
            File.WriteAllText(Path.Combine(xdg, "codeninja", "settings.json"),
                $"{{\"codeIntel\":{{\"repoMapTokens\":{budget}}}}}");
            File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), "{\"CODEINTEL\":{}}");
            File.WriteAllText(Path.Combine(project, ".codeninja", "settings.local.json"), "{\"codeIntel\":{}}");
            Assert.Equal(budget, SettingsLoader.Load(project, null, xdg, userHomeOverride: home).CodeIntel!.RepoMapTokens);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public void RepoMapNonpositiveBudgetSurvivesEveryPrecedenceLayer(int budget)
    {
        var root = Directory.CreateTempSubdirectory("cn-map-settings-").FullName;
        var project = Path.Combine(root, "project");
        var xdg = Path.Combine(root, "xdg");
        var home = Path.Combine(root, "home");
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(xdg, "codeninja"));
        try
        {
            Assert.Equal(4096, SettingsLoader.Load(project, null, xdg, userHomeOverride: home).CodeIntel!.RepoMapTokens);
            var layers = new[] { Path.Combine(xdg, "codeninja", "settings.json"),
                Path.Combine(project, ".codeninja", "settings.json"), Path.Combine(project, ".codeninja", "settings.local.json") };
            foreach (var layer in layers)
            {
                File.WriteAllText(layer, $"{{\"codeIntel\":{{\"repoMapTokens\":{budget}}}}}");
                Assert.Equal(budget, SettingsLoader.Load(project, null, xdg, userHomeOverride: home).CodeIntel!.RepoMapTokens);
                File.WriteAllText(layer, "{\"codeIntel\":{\"repoMapTokens\":4096}}");
            }
            Assert.Equal(budget, SettingsLoader.Load(project, new Settings(CodeIntel: new CodeIntelSettings(budget)), xdg, userHomeOverride: home).CodeIntel!.RepoMapTokens);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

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
            var loaded = SettingsLoader.Load(projectDir, null, xdgDir, userHomeOverride: homeDir);
            Assert.Equal("local-profile", loaded.DefaultProfile);
            Assert.Equal(30000, loaded.Tools?.MaxResultChars);
            Assert.True(loaded.Search?.RespectIgnore);

            // 2. With CLI flag override: flags win
            var cliOverrides = new Settings(DefaultProfile: "cli-flag-profile");
            var loadedWithFlags = SettingsLoader.Load(projectDir, cliOverrides, xdgDir, userHomeOverride: homeDir);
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
    public void MergeSettings_ProfileReplacesAsAWholeByName()
    {
        // Base settings with GLM-5.3 default
        var defaults = BuiltInProfiles.GetDefaultSettings();
        var originalGlm = defaults.Profiles!["GLM-5.3"];
        Assert.Equal("searchReplace", originalGlm.EditFormat);
        Assert.Equal("glm", originalGlm.PromptVariant);
        Assert.Equal("glm-5.3", originalGlm.ModelId);

        // Custom override redefining GLM-5.3 with only modelId and provider
        var customGlm = new Profile(
            ModelId: "custom-glm-model",
            Provider: new ProviderSettings(Endpoint: "https://custom.endpoint/v1", ApiKey: "custom-key"),
            Protocol: "chat-completions",
            EditFormat: null, // Note: replaced as a whole, does NOT retain "searchReplace"
            PromptVariant: null
        );

        var higher = new Settings(
            Profiles: new Dictionary<string, Profile>
            {
                ["GLM-5.3"] = customGlm
            }
        );

        var merged = SettingsLoader.MergeSettings(defaults, higher);

        // GLM-5.3 is replaced as a whole
        var mergedGlm = merged.Profiles!["GLM-5.3"];
        Assert.Equal("custom-glm-model", mergedGlm.ModelId);
        Assert.Equal("https://custom.endpoint/v1", mergedGlm.Provider?.Endpoint);
        Assert.Null(mergedGlm.EditFormat); // Replaced as a whole (AD-13), not merged field by field
        Assert.Null(mergedGlm.PromptVariant);

        // Other profiles are preserved
        Assert.True(merged.Profiles.ContainsKey("DeepSeek-V4.1-Flash"));
        Assert.True(merged.Profiles.ContainsKey("Kimi K3"));
        Assert.True(merged.Profiles.ContainsKey("Qwen3.8"));
    }

    private static Settings ProfileSettings(params (string Name, string ModelId)[] profiles) =>
        new(Profiles: profiles.ToDictionary(p => p.Name, p => new Profile(ModelId: p.ModelId)));

    // DW-177: a case-only override takes the higher tier's spelling as well as its value.
    [Fact]
    public void MergeSettings_CaseOnlyProfileOverride_KeepsTheHigherTiersSpelling()
    {
        var merged = SettingsLoader.MergeSettings(
            ProfileSettings(("Kimi K3", "lower")),
            ProfileSettings(("KIMI K3", "higher")));

        var entry = Assert.Single(merged.Profiles!);
        Assert.Equal("KIMI K3", entry.Key);
        Assert.Equal("higher", entry.Value.ModelId);
        Assert.Equal("higher", merged.Profiles!["kimi k3"].ModelId);
        Assert.Equal("higher", merged.Profiles["Kimi K3"].ModelId);
    }

    // DW-177: across three tiers, merged lowest first, the top tier decides the spelling.
    [Fact]
    public void MergeSettings_CaseOnlyProfileOverrideAcrossThreeTiers_KeepsTheTopTiersSpelling()
    {
        var merged = SettingsLoader.MergeSettings(
            SettingsLoader.MergeSettings(
                ProfileSettings(("Kimi K3", "lower")),
                ProfileSettings(("KIMI K3", "middle"))),
            ProfileSettings(("kimi k3", "top")));

        var entry = Assert.Single(merged.Profiles!);
        Assert.Equal("kimi k3", entry.Key);
        Assert.Equal("top", entry.Value.ModelId);
        Assert.Equal("top", merged.Profiles!["KIMI K3"].ModelId);
    }

    // DW-177: the same spelling in both tiers stays one entry with the higher value.
    [Fact]
    public void MergeSettings_SameSpellingProfileOverride_KeepsTheSpellingAndTakesTheHigherValue()
    {
        var merged = SettingsLoader.MergeSettings(
            ProfileSettings(("GLM-5.3", "lower")),
            ProfileSettings(("GLM-5.3", "higher")));

        var entry = Assert.Single(merged.Profiles!);
        Assert.Equal("GLM-5.3", entry.Key);
        Assert.Equal("higher", entry.Value.ModelId);
    }

    // DW-177: a profile only the lower tier defines keeps its spelling and value.
    [Fact]
    public void MergeSettings_ProfileOnlyInLowerTier_KeepsTheLowerTiersSpelling()
    {
        var merged = SettingsLoader.MergeSettings(
            ProfileSettings(("Kimi K3", "lower")),
            ProfileSettings(("GLM-5.3", "other")));

        Assert.Equal(2, merged.Profiles!.Count);
        Assert.Contains("Kimi K3", merged.Profiles.Keys);
        Assert.Contains("GLM-5.3", merged.Profiles.Keys);
        Assert.Equal("lower", merged.Profiles["kimi k3"].ModelId);
        Assert.Equal("other", merged.Profiles["glm-5.3"].ModelId);
    }

    // DW-177: taking the higher tier's spelling does not move the profile; listings and Jev candidates follow this order.
    [Fact]
    public void MergeSettings_CaseOnlyProfileOverride_KeepsTheProfilesPosition()
    {
        var merged = SettingsLoader.MergeSettings(
            ProfileSettings(("GLM-5.3", "a"), ("Kimi K3", "lower"), ("Qwen3.8", "c")),
            ProfileSettings(("KIMI K3", "higher")));

        Assert.Equal(["GLM-5.3", "KIMI K3", "Qwen3.8"], merged.Profiles!.Keys);
    }

    [Fact]
    public void ComponentReadsTypedSlice_WithoutSecondParser()
    {
        var settings = BuiltInProfiles.GetDefaultSettings();

        // Components receive typed slices directly
        ToolSettings tools = settings.Tools!;
        SearchSettings search = settings.Search!;
        ClaudeSettings claude = settings.Claude!;
        CodeIntelSettings codeIntel = settings.CodeIntel!;

        Assert.NotNull(tools);
        Assert.Equal(10000, tools.MaxResultChars);
        Assert.False(search.RespectIgnore);
        Assert.True(claude.Hooks);
        Assert.True(claude.Skills);
        Assert.True(claude.Agents);
        Assert.Equal(4096, codeIntel.RepoMapTokens);
    }

    [Fact]
    public void SearchSettings_GranularMerge_EmptySearchObjectPreservesLowerLayer()
    {
        var lower = new Settings(Search: new SearchSettings(RespectIgnore: true));
        var root = Directory.CreateTempSubdirectory("cn-search-settings-").FullName;
        try
        {
            var path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, "{\"search\":{}}");
            var higher = SettingsLoader.LoadAndValidateSettingsFile(path);
            var merged = SettingsLoader.MergeSettings(lower, higher);
            Assert.True(merged.Search?.RespectIgnore);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void SearchSettings_GranularMerge_ExplicitFalseOverridesLowerLayerTrue()
    {
        var lower = new Settings(Search: new SearchSettings(RespectIgnore: true));
        var root = Directory.CreateTempSubdirectory("cn-search-settings-").FullName;
        try
        {
            var path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, "{\"search\":{\"respectIgnore\":false}}");
            var higher = SettingsLoader.LoadAndValidateSettingsFile(path);
            var merged = SettingsLoader.MergeSettings(lower, higher);
            Assert.False(merged.Search?.RespectIgnore);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CodeIntelSettings_GranularMerge_EmptyObjectPreservesLowerLayer()
    {
        var lower = new Settings(CodeIntel: new CodeIntelSettings(RepoMapTokens: 2048));
        var root = Directory.CreateTempSubdirectory("cn-codeintel-settings-").FullName;
        try
        {
            var path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, "{\"codeIntel\":{}}");
            var higher = SettingsLoader.LoadAndValidateSettingsFile(path);
            var merged = SettingsLoader.MergeSettings(lower, higher);
            Assert.Equal(2048, merged.CodeIntel?.RepoMapTokens);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CodeIntelSettings_GranularMerge_ExplicitZeroOverridesLowerLayer()
    {
        var lower = new Settings(CodeIntel: new CodeIntelSettings(RepoMapTokens: 2048));
        var root = Directory.CreateTempSubdirectory("cn-codeintel-settings-").FullName;
        try
        {
            var path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, "{\"codeIntel\":{\"repoMapTokens\":0}}");
            var higher = SettingsLoader.LoadAndValidateSettingsFile(path);
            var merged = SettingsLoader.MergeSettings(lower, higher);
            Assert.Equal(0, merged.CodeIntel?.RepoMapTokens);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
