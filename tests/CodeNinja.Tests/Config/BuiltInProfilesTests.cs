using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

public class BuiltInProfilesTests
{
    [Fact]
    public void FreshInstall_ContainsAllFourBuiltInProfiles()
    {
        var settings = BuiltInProfiles.GetDefaultSettings();
        Assert.NotNull(settings.Profiles);

        string[] expectedProfiles = { "GLM-5.3", "DeepSeek-V4.1-Flash", "Kimi K3", "Qwen3.8" };

        foreach (string name in expectedProfiles)
        {
            Assert.True(settings.Profiles.ContainsKey(name), $"Profile '{name}' was not found in built-in profiles.");
            var profile = settings.Profiles[name];

            // Verify each sets model id, provider, protocol `chat-completions`, sampling, reasoningEffort, prompt variant, editFormat and extras
            Assert.False(string.IsNullOrWhiteSpace(profile.ModelId), $"Profile '{name}' must have a non-empty ModelId");
            Assert.NotNull(profile.Provider);
            Assert.False(string.IsNullOrWhiteSpace(profile.Provider.Endpoint), $"Profile '{name}' must have a provider endpoint");
            Assert.False(string.IsNullOrWhiteSpace(profile.Provider.ApiKey ?? profile.ApiKey), $"Profile '{name}' must have an API key reference");
            Assert.Equal("chat-completions", profile.Protocol);
            Assert.NotNull(profile.Sampling);
            Assert.False(string.IsNullOrWhiteSpace(profile.ReasoningEffort), $"Profile '{name}' must have reasoningEffort");
            Assert.False(string.IsNullOrWhiteSpace(profile.PromptVariant), $"Profile '{name}' must have promptVariant");
            Assert.False(string.IsNullOrWhiteSpace(profile.EditFormat), $"Profile '{name}' must have editFormat");
            Assert.NotNull(profile.Extras);
            Assert.True(profile.Extras.Count > 0, $"Profile '{name}' must have provider extras");
        }
    }

    [Fact]
    public void BuiltInProfiles_SpecificDetailsMatchSpineRequirements()
    {
        var profiles = BuiltInProfiles.GetBuiltInProfiles();

        // 1. GLM-5.3
        var glm = profiles["GLM-5.3"];
        Assert.Equal("glm-5.3", glm.ModelId);
        Assert.Equal("searchReplace", glm.EditFormat);
        Assert.Equal("glm", glm.PromptVariant);
        Assert.Equal(1.0, glm.Sampling?.Temperature);
        Assert.Equal("high", glm.ReasoningEffort);

        // 2. DeepSeek-V4.1-Flash
        var deepseek = profiles["DeepSeek-V4.1-Flash"];
        Assert.Equal("deepseek-flash", deepseek.ModelId);
        Assert.Equal("searchReplace", deepseek.EditFormat);
        Assert.Equal("deepseek", deepseek.PromptVariant);
        // The model's template accepts only low/high/xhigh/max.
        Assert.Equal("high", deepseek.ReasoningEffort);

        // 3. Kimi K3
        var kimi = profiles["Kimi K3"];
        Assert.Equal("kimi-k3", kimi.ModelId);
        Assert.Equal("searchReplace", kimi.EditFormat);
        Assert.Equal("kimi", kimi.PromptVariant);
        Assert.Equal(1.0, kimi.Sampling?.Temperature);
        // Moonshot allows only top_p 0.95 for kimi-k3.
        Assert.Equal(0.95, kimi.Sampling?.TopP);
        Assert.Equal("high", kimi.ReasoningEffort);

        // 4. Qwen3.8
        var qwen = profiles["Qwen3.8"];
        Assert.Equal("qwen3.8", qwen.ModelId);
        Assert.Equal("searchReplace", qwen.EditFormat);
        Assert.Equal("qwen", qwen.PromptVariant);
        Assert.Equal(1.0, qwen.Sampling?.Temperature);
        Assert.Equal(0.95, qwen.Sampling?.TopP);
        Assert.Equal(20, qwen.Sampling?.TopK);
        Assert.Equal("high", qwen.ReasoningEffort);
    }

    public static TheoryData<string, string, string> FireworksProfiles => new()
    {
        { "fireworks/glm-5.3", "GLM-5.3", "accounts/fireworks/models/glm-5p3" },
        { "fireworks/deepseek-v4.1-flash", "DeepSeek-V4.1-Flash", "accounts/fireworks/models/deepseek-v4p1-flash" },
        { "fireworks/kimi-k3", "Kimi K3", "accounts/fireworks/models/kimi-k3" },
        { "fireworks/qwen3.8", "Qwen3.8", "accounts/fireworks/models/qwen3p8-2p4t-a95b" }
    };

    [Theory]
    [MemberData(nameof(FireworksProfiles))]
    public void FireworksProfiles_UseFireworks_AndShareTheVendorModelTuning(string name, string vendorName, string modelId)
    {
        var profiles = BuiltInProfiles.GetBuiltInProfiles();
        var fireworks = profiles[name];
        var vendor = profiles[vendorName];

        Assert.Equal(modelId, fireworks.ModelId);
        Assert.Equal("https://api.fireworks.ai/inference/v1", fireworks.Provider?.Endpoint);
        Assert.Equal("${FIREWORKS_API_KEY}", fireworks.Provider?.ApiKey);
        Assert.Equal("chat-completions", fireworks.Protocol);

        // Model-level tuning is defined once per model and shared.
        Assert.Equal(vendor.Sampling, fireworks.Sampling);
        Assert.Equal(vendor.ReasoningEffort, fireworks.ReasoningEffort);
        Assert.Equal(vendor.PromptVariant, fireworks.PromptVariant);
        Assert.Equal(vendor.EditFormat, fireworks.EditFormat);

        // Fireworks rejects preserve_thinking with HTTP 400; every other vendor extra is kept.
        Assert.NotNull(fireworks.Extras);
        Assert.DoesNotContain(fireworks.Extras, e => string.Equals(e.Key, "preserve_thinking", StringComparison.OrdinalIgnoreCase));
        foreach (var (key, value) in vendor.Extras!.Where(e => e.Key != "preserve_thinking"))
        {
            Assert.Equal(value, fireworks.Extras[key]);
        }

        // The vendor profile keeps its own endpoint and extras.
        Assert.NotEqual(fireworks.Provider?.Endpoint, vendor.Provider?.Endpoint);
        Assert.True(vendor.Extras!.ContainsKey("preserve_thinking"));
    }

    [Fact]
    public void FireworksProfileNames_AreConstants_AndQwenKeepsTopK()
    {
        var profiles = BuiltInProfiles.GetBuiltInProfiles();
        Assert.Equal(
            ["fireworks/glm-5.3", "fireworks/deepseek-v4.1-flash", "fireworks/kimi-k3", "fireworks/qwen3.8"],
            new[] { BuiltInProfiles.FireworksGlm53, BuiltInProfiles.FireworksDeepSeekV41Flash, BuiltInProfiles.FireworksKimiK3, BuiltInProfiles.FireworksQwen38 });
        Assert.Equal(20, profiles[BuiltInProfiles.FireworksQwen38].Extras!["top_k"]);
        Assert.Equal("high", profiles[BuiltInProfiles.FireworksDeepSeekV41Flash].ReasoningEffort);
    }

    // The built-in settings choose no profile, so a start without --profile or defaultProfile can be told apart; such a
    // start tries GLM-5.3 first, then the other built-in profiles in this order (aliases are not candidates).
    [Fact]
    public void DefaultSettings_ChooseNoProfile_AndStartCandidatesAreTheThirteenBuiltInsInOrder()
    {
        Assert.Null(BuiltInProfiles.GetDefaultSettings().DefaultProfile);
        Assert.Equal("GLM-5.3", BuiltInProfiles.DefaultName);
        Assert.Equal(
            ["GLM-5.3", "DeepSeek-V4.1-Flash", "Kimi K3", "Qwen3.8", "fireworks/glm-5.3", "fireworks/deepseek-v4.1-flash",
             "fireworks/kimi-k3", "fireworks/qwen3.8", "chatgpt/gpt-6.1-sol",
             "Claude Opus 5.5", "Claude Fable 5.1", "Claude Sonnet 5.5", "Claude Haiku 5.5"],
            BuiltInProfiles.StartCandidates);
        var profiles = BuiltInProfiles.GetBuiltInProfiles();
        // Every built-in profile is a candidate; the other keys are aliases of one.
        Assert.All(BuiltInProfiles.StartCandidates, name => Assert.True(profiles.ContainsKey(name)));
        Assert.Equal(BuiltInProfiles.StartCandidates.Count, profiles.Values.Distinct(ReferenceEqualityComparer.Instance).Count());
    }

    [Fact]
    public void BuiltInProfiles_ResolveThroughSettingsMergingUnchanged()
    {
        var defaults = BuiltInProfiles.GetDefaultSettings();
        var higher = new Settings(Profiles: new Dictionary<string, Profile>
        {
            ["my-profile"] = new Profile(ModelId: "mine", Provider: new ProviderSettings("https://example.invalid/v1"))
        });

        var merged = SettingsLoader.MergeSettings(defaults, higher);

        foreach (var (name, profile) in defaults.Profiles!)
        {
            Assert.Same(profile, merged.Profiles![name]);
        }
        Assert.True(merged.Profiles!.ContainsKey("my-profile"));
        Assert.Null(merged.DefaultProfile);
        Assert.Equal("my-profile", SettingsLoader.MergeSettings(defaults, new Settings(DefaultProfile: "my-profile")).DefaultProfile);
    }

    // Story 14.3: the built-in ChatGPT subscription profile, pinned field by field.
    [Fact]
    public void ChatGptProfile_HasExactlyTheSpecifiedFields()
    {
        Assert.Equal("chatgpt/gpt-6.1-sol", BuiltInProfiles.ChatGptGpt61Sol);
        var profile = BuiltInProfiles.GetBuiltInProfiles()[BuiltInProfiles.ChatGptGpt61Sol];

        Assert.Equal(
            new Profile(
                ModelId: "gpt-6.1-sol",
                Provider: new ProviderSettings(Endpoint: "https://chatgpt.com/backend-api/codex", ApiKey: null, Auth: "chatgpt"),
                Protocol: "responses",
                Sampling: null,
                ReasoningEffort: "high",
                PromptVariant: "openai",
                EditFormat: "searchReplace",
                Extras: null,
                ApiKey: null,
                ContextWindow: 272_000,
                LoopLimit: 3),
            profile);
        Assert.Equal(profile, BuiltInProfiles.GetDefaultSettings().Profiles![BuiltInProfiles.ChatGptGpt61Sol]);
    }

    [Fact]
    public void ChatGptProfile_HasNoAlias_ResolvesWithoutAnyVariable_AndLeavesTheDefaultProfileAlone()
    {
        var profiles = BuiltInProfiles.GetBuiltInProfiles();
        var profile = profiles[BuiltInProfiles.ChatGptGpt61Sol];

        Assert.Equal([BuiltInProfiles.ChatGptGpt61Sol], profiles.Where(e => ReferenceEquals(e.Value, profile) || e.Value.Equals(profile)).Select(e => e.Key));
        Assert.False(profiles.ContainsKey("gpt-6.1-sol"));
        Assert.Equal(profile, ProfileResolver.ResolveProfile(BuiltInProfiles.GetDefaultSettings(), BuiltInProfiles.ChatGptGpt61Sol));
        Assert.Equal(BuiltInProfiles.Glm53, BuiltInProfiles.StartCandidates[0]);
    }

    [Fact]
    public void EveryProfile_SetsLoopLimit3_OnlyTheChatGptProfileUsesTheSignIn_AndOnlyTheClaudeProfilesSpeakAnthropic()
    {
        foreach (var (name, profile) in BuiltInProfiles.GetBuiltInProfiles())
        {
            bool chatGpt = string.Equals(name, BuiltInProfiles.ChatGptGpt61Sol, StringComparison.OrdinalIgnoreCase);
            bool claude = profile.ModelId!.StartsWith("claude-", StringComparison.Ordinal);
            Assert.Equal(3, profile.LoopLimit);
            Assert.Equal(chatGpt ? "chatgpt" : null, profile.Provider?.Auth);
            Assert.Equal(chatGpt ? "responses" : claude ? "anthropic" : "chat-completions", profile.Protocol);
        }
    }

    public static TheoryData<string, string> ClaudeProfiles => new()
    {
        { "Claude Opus 5.5", "claude-opus-5-5" },
        { "Claude Fable 5.1", "claude-fable-5-1" },
        { "Claude Sonnet 5.5", "claude-sonnet-5-5" },
        { "Claude Haiku 5.5", "claude-haiku-5-5" }
    };

    [Theory]
    [MemberData(nameof(ClaudeProfiles))]
    public void ClaudeProfile_HasExactlyTheSpecifiedFields_AndItsModelIdAsItsOneAlias(string name, string modelId)
    {
        var profiles = BuiltInProfiles.GetBuiltInProfiles();
        var profile = profiles[name];

        Assert.Equal(
            new Profile(
                ModelId: modelId,
                Provider: new ProviderSettings(Endpoint: null, ApiKey: "${ANTHROPIC_API_KEY}", Auth: null),
                Protocol: "anthropic",
                Sampling: null,
                ReasoningEffort: "high",
                PromptVariant: "openai",
                EditFormat: "searchReplace",
                Extras: null,
                ApiKey: null,
                ContextWindow: 1_000_000,
                LoopLimit: 3),
            profile);
        Assert.Equal([name, modelId], profiles.Where(e => ReferenceEquals(e.Value, profile)).Select(e => e.Key));
        Assert.Equal(profile, BuiltInProfiles.GetDefaultSettings().Profiles![name]);
    }

    [Fact]
    public void ClaudeProfileNames_AreConstants_InStartOrder_AfterTheChatGptProfile()
    {
        string[] names = [BuiltInProfiles.ClaudeOpus55, BuiltInProfiles.ClaudeFable51, BuiltInProfiles.ClaudeSonnet55, BuiltInProfiles.ClaudeHaiku55];
        Assert.Equal(["Claude Opus 5.5", "Claude Fable 5.1", "Claude Sonnet 5.5", "Claude Haiku 5.5"], names);
        Assert.Equal(names, BuiltInProfiles.StartCandidates.SkipWhile(n => n != BuiltInProfiles.ChatGptGpt61Sol).Skip(1));
    }

    [Fact]
    public void ClaudeProfile_PassesSettingsValidation_WhenWrittenAsASettingsProfile()
    {
        string file = Path.Combine(Path.GetTempPath(), "cn-claude-profile-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(file, """
                {
                    "profiles": {
                        "mine": {
                            "modelId": "claude-haiku-5-5",
                            "provider": { "apiKey": "${ANTHROPIC_API_KEY}" },
                            "protocol": "anthropic",
                            "reasoningEffort": "high",
                            "promptVariant": "openai",
                            "editFormat": "searchReplace",
                            "contextWindow": 1000000,
                            "loopLimit": 3
                        }
                    }
                }
                """);

            Assert.Equal(BuiltInProfiles.GetBuiltInProfiles()[BuiltInProfiles.ClaudeHaiku55],
                SettingsLoader.LoadAndValidateSettingsFile(file).Profiles!["mine"]);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ChatGptProfile_PassesSettingsValidation_WhenWrittenAsASettingsProfile()
    {
        string file = Path.Combine(Path.GetTempPath(), "cn-chatgpt-profile-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(file, """
                {
                    "profiles": {
                        "mine": {
                            "modelId": "gpt-6.1-sol",
                            "provider": { "endpoint": "https://chatgpt.com/backend-api/codex", "auth": "chatgpt" },
                            "protocol": "responses",
                            "reasoningEffort": "high",
                            "promptVariant": "openai",
                            "editFormat": "searchReplace",
                            "contextWindow": 272000,
                            "loopLimit": 3
                        }
                    }
                }
                """);

            Assert.Equal(BuiltInProfiles.GetBuiltInProfiles()[BuiltInProfiles.ChatGptGpt61Sol],
                SettingsLoader.LoadAndValidateSettingsFile(file).Profiles!["mine"]);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
