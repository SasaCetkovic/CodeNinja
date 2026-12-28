using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

/// <summary>
/// The embedded provider definitions form the defaults layer and cover every shipped API profile.
/// </summary>
public class DefaultProvidersTests
{
    private static readonly JsonSerializerOptions Options = new(TestJson.Options) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static readonly IReadOnlyList<(string Name, ProviderDefinition Definition)> Baseline =
    [
        ("zhipu", new("https://open.bigmodel.cn/api/paas/v4/", "${ZHIPU_API_KEY}", "chat-completions")),
        ("deepseek", new("https://api.deepseek.com/v1", "${DEEPSEEK_API_KEY}", "chat-completions")),
        ("moonshot", new("https://api.moonshot.cn/v1", "${MOONSHOT_API_KEY}", "chat-completions")),
        ("openai", new("https://api.openai.com/v1", "${OPENAI_API_KEY}", "responses")),
        ("openrouter", new("https://openrouter.ai/api/v1", "${OPENROUTER_API_KEY}", "chat-completions")),
        ("mistral", new("https://api.mistral.ai/openai/v1", "${MISTRAL_API_KEY}", "chat-completions")),
        ("fireworks", new("https://api.fireworks.ai/inference/v1", "${FIREWORKS_API_KEY}", "chat-completions")),
        ("anthropic", new(null, "${ANTHROPIC_API_KEY}", "anthropic")),
        ("chatgpt", new("https://chatgpt.com/backend-api/codex", null, "responses", "chatgpt"))
    ];

    [Fact]
    public void TheShippedDefinitions_AreTheBuiltInTable_InOrder()
    {
        var shipped = DefaultProviders.Load();

        Assert.Equal(Baseline.Select(b => b.Name), shipped.Keys);
        Assert.All(Baseline, b => Assert.Equal(b.Definition, shipped[b.Name]));
    }

    [Fact]
    public void TheShippedDefinitions_AreTheDefaultsLayer_AndDefineEveryShippedProfilesProvider()
    {
        var defaults = DefaultSettings.Get();

        Assert.Equal(JsonSerializer.Serialize(DefaultProviders.Load(), Options), JsonSerializer.Serialize(defaults.Providers, Options));
        Assert.All(DefaultProfiles.Load(), p => Assert.True(p.IsHarness || defaults.Providers!.ContainsKey(p.Provider!), p.Name));
    }

    [Fact]
    public void TheDefaultsOutput_IsTheProvidersMap_TwoSpaceIndented_AndValidSettings()
    {
        string json = DefaultProviders.Json();

        Assert.StartsWith("{\n  \"providers\": {\n    \"zhipu\": {\n      \"endpoint\": \"https://open.bigmodel.cn/api/paas/v4/\",\n",
            json.ReplaceLineEndings("\n"));
        Assert.EndsWith("}\n", json);
        string file = Path.Combine(Directory.CreateTempSubdirectory("cn-default-providers-").FullName, "settings.json");
        try
        {
            File.WriteAllText(file, json);
            Assert.Equal(
                JsonSerializer.Serialize(DefaultProviders.Load(), Options),
                JsonSerializer.Serialize(SettingsLoader.LoadAndValidateSettingsFile(file).Providers, Options));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }
}
