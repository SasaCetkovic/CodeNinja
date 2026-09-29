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
        Assert.Equal("medium", deepseek.ReasoningEffort);

        // 3. Kimi K3
        var kimi = profiles["Kimi K3"];
        Assert.Equal("kimi-k3", kimi.ModelId);
        Assert.Equal("searchReplace", kimi.EditFormat);
        Assert.Equal("kimi", kimi.PromptVariant);
        Assert.Equal(1.0, kimi.Sampling?.Temperature);
        Assert.Equal(1.0, kimi.Sampling?.TopP);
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
}
