using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Providers;
using Xunit;

namespace CodeNinja.Tests.Config;

/// <summary>
/// Verify the shipped profiles' fallback order, effective request fields and external harness definitions.
/// </summary>
public class DefaultProfilesTests
{
    private static readonly JsonSerializerOptions Options = new(TestJson.Options) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>A starter profile's effective request fields after resolving its provider.</summary>
    public sealed record Pinned(
        string Model,
        string? Endpoint,
        string? ApiKey,
        string Protocol,
        bool SignIn,
        string? Sampling,
        string Effort,
        string PromptVariant,
        string? Extras,
        int ContextWindow);

    /// <summary>Main profiles in fallback order.</summary>
    public static readonly IReadOnlyList<(string Name, Pinned Values)> Baseline =
    [
        ("GLM-5.3", new("glm-5.3", "https://open.bigmodel.cn/api/paas/v4/", "${ZHIPU_API_KEY}", "chat-completions", false,
            """{"temperature":1}""", "high", "glm", """{"preserve_thinking":true}""", 1_000_000)),
        ("DeepSeek-V4.1-Flash-1214", new("deepseek-flash", "https://api.deepseek.com/v1", "${DEEPSEEK_API_KEY}", "chat-completions", false,
            """{"temperature":1}""", "high", "deepseek", """{"preserve_thinking":true}""", 1_000_000)),
        ("Kimi K3.1 Pro", new("kimi-k3.1-pro", "https://api.moonshot.cn/v1", "${MOONSHOT_API_KEY}", "chat-completions", false,
            """{"temperature":1,"topP":0.95}""", "high", "kimi", """{"preserve_thinking":true}""", 1_048_576)),
        ("Mistral 5 Flash", new("mistral-5-flash", "https://api.mistral.ai/openai/v1", "${MISTRAL_API_KEY}", "chat-completions", false,
            null, "high", "default", null, 1_048_576)),
        ("fireworks/qwen4-max", new("accounts/fireworks/models/qwen4-max", "https://api.fireworks.ai/inference/v1",
            "${FIREWORKS_API_KEY}", "chat-completions", false, """{"temperature":1,"topP":0.95,"topK":20}""", "high", "qwen",
            """{"top_k":20}""", 1_000_000)),
        ("chatgpt/gpt-6.3-astra", new("gpt-6.3-astra", "https://chatgpt.com/backend-api/codex", null, "responses", true, null, "high",
            "openai", null, 272_000)),
        ("Claude Haiku 5.5", new("claude-haiku-5-5", null, "${ANTHROPIC_API_KEY}", "anthropic", false, null, "high", "claude", null, 1_000_000))
    ];

    private static string? Json<T>(T? value) where T : class =>
        value is null || value is Dictionary<string, object?> { Count: 0 } ? null : JsonSerializer.Serialize(value, Options);

    /// <summary>Harness profiles follow the main profiles.</summary>
    public static readonly IReadOnlyList<(string Name, string Description)> Harnesses =
    [
        ("claude", "Claude Code (claude -p) with its own tools, models and sign-in; read-only unless the session is in edit mode."),
        ("agy", "Antigravity (agy -p) with its own tools, models and sign-in; read-only unless the session is in edit mode."),
        ("codex", "The Codex CLI (codex exec) with its own tools, models and sign-in; read-only unless the session is in edit mode."),
        ("opencode", "opencode (opencode run) with its own tools and sign-in, on its configured default model; read-only unless the " +
                     "session is in edit mode.")
    ];

    [Fact]
    public void TheShippedProfiles_AreTheBuiltInOnes_InOrder_AllMain_WithACostOnlyOnTheSubscription_AndNoDescription()
    {
        var shipped = DefaultProfiles.Load();
        var main = shipped.Take(Baseline.Count).ToList();

        Assert.Equal(Baseline.Count + Harnesses.Count, shipped.Count);
        Assert.Equal(Baseline.Select(b => b.Name), main.Select(p => p.Name));
        Assert.All(main, p => Assert.Equal(Profile.MainType, p.Type));
        Assert.All(main, p => Assert.Null(p.Description));
        Assert.Equal(["chatgpt/gpt-6.3-astra"], shipped.Where(p => p.Cost is not null).Select(p => p.Name));
        Assert.Equal("subscription", shipped.Single(p => p.Cost is not null).Cost);
    }

    /// <summary>
    /// After the main profiles come the four harness profiles: <c>sub</c>, each on the provider of its name, with
    /// no model, effort or cost (the CLI's own), and a description of the CLI.
    /// </summary>
    [Fact]
    public void TheShippedHarnessProfiles_FollowTheMainOnes_EachOnItsOwnProvider_WithOnlyADescription()
    {
        var harnesses = DefaultProfiles.Load().Skip(Baseline.Count).ToList();

        Assert.Equal(Harnesses, harnesses.Select(p => (p.Name, p.Description!)));
        Assert.All(harnesses, p =>
        {
            Assert.Equal(new Profile(p.Name, Profile.SubType, p.Name, Description: p.Description), p);
            Assert.True(p.IsHarness);
        });
    }

    [Fact]
    public void EachShippedMainProfile_DeclaresItsOwnOrderedEffortOptions()
    {
        foreach (var profile in DefaultProfiles.Load().Where(p => !p.IsSub))
        {
            var expected = profile.Provider switch
            {
                "deepseek" => "high|low|xhigh|max",
                "moonshot" or "mistral" => "high|low|max",
                "anthropic" => "high|low|medium|xhigh|max",
                _ => "high|low|medium|xhigh"
            };
            Assert.Equal(expected, profile.Effort);
            Assert.Equal(expected.Split('|'), profile.EffortOptions);
        }
    }

    [Fact]
    public void EachShippedProfile_ResolvesToTheBuiltInRequestFields()
    {
        var shipped = DefaultProfiles.Load();

        foreach (var (name, expected) in Baseline)
        {
            // The shipped provider definition filled in, with the key references as they were (no ${VAR} expanded).
            var profile = ProfileResolver.WithProviderDefaults(DefaultSettings.Get(), shipped.Single(p => p.Name == name));
            var actual = new Pinned(
                profile.Model!,
                profile.Endpoint,
                profile.ApiKey,
                ProtocolClientSupport.ProtocolOf(profile),
                ProtocolClientSupport.UsesChatGptSignIn(profile),
                Json(profile.Sampling),
                profile.EffectiveEffort!,
                profile.PromptVariant!,
                Json(profile.Extras),
                profile.ContextWindow!.Value);

            Assert.Equal(expected, actual);
            Assert.Equal(EditFormats.SearchReplace, profile.EditFormat);
            Assert.Equal(3, profile.LoopLimit);
        }
    }

    /// <summary>
    /// Resolving fills a profile's endpoint, key and protocol from the provider definition its <c>provider</c> names, then
    /// expands the key: a settings layer's definition replaces the shipped one of the same name, and an unset variable
    /// names the profile.
    /// </summary>
    [Fact]
    public void Resolving_FillsTheProviderDefinition_ExpandsTheKey_AndALayersDefinitionReplacesTheShippedOne()
    {
        string variable = "CN_PROFILE_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "secret");
        try
        {
            var glm = DefaultProfiles.Load().Single(p => p.Name == "GLM-5.3");
            var overridden = SettingsLoader.MergeSettings(DefaultSettings.Get(), new Settings(Providers: new()
            {
                ["zhipu"] = new ProviderDefinition("https://open.bigmodel.example/v4", "${" + variable + "}")
            }));

            var resolved = ProfileResolver.ResolveProfile(overridden, glm);

            Assert.Equal(("https://open.bigmodel.example/v4", "secret", null), (resolved.Endpoint, resolved.ApiKey, resolved.Protocol));
            var unset = Assert.Throws<UnsetEnvironmentVariableException>(() => ProfileResolver.ResolveProfile(
                overridden with { Providers = new() { ["zhipu"] = new("https://e", "${" + variable + "_UNSET}") } }, glm));
            Assert.Equal(variable + "_UNSET", unset.VariableName);
            Assert.Contains("GLM-5.3", unset.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    /// <summary>
    /// README's Moonshot example: a provider definition of its own (<c>moonshot-anthropic</c>) gives a profile another
    /// endpoint and protocol on the same key.
    /// </summary>
    [Fact]
    public void AProviderDefinitionOfItsOwn_GivesAProfileItsEndpointProtocolAndKey()
    {
        var settings = SettingsLoader.MergeSettings(DefaultSettings.Get(), new Settings(Providers: new()
        {
            ["moonshot-anthropic"] = new ProviderDefinition("https://api.moonshot.ai/anthropic", "${MOONSHOT_API_KEY}", "anthropic")
        }));
        var profile = new Profile("kimi-anthropic", Provider: "moonshot-anthropic", Model: "kimi-k3.1-pro", PromptVariant: "kimi");

        var filled = ProfileResolver.WithProviderDefaults(settings, profile);

        Assert.Equal(("https://api.moonshot.ai/anthropic", "anthropic", "${MOONSHOT_API_KEY}", null),
            (filled.Endpoint, filled.Protocol, filled.ApiKey, filled.Auth));
        // A provider with no definition, and a harness, add nothing.
        var undefined = profile with { Provider = "nowhere" };
        Assert.Same(undefined, ProfileResolver.WithProviderDefaults(settings, undefined));
        var harness = new Profile("cx", Type: "sub", Provider: "codex");
        Assert.Same(harness, ProfileResolver.WithProviderDefaults(settings, harness));
    }

    [Fact]
    public void TheDefaultsOutput_IsTheProfilesArray_TwoSpaceIndented_AndValidSettings()
    {
        string json = DefaultProfiles.Json();

        Assert.StartsWith("{\n  \"profiles\": [\n    {\n      \"name\": \"GLM-5.3\",\n", json.ReplaceLineEndings("\n"));
        Assert.EndsWith("}\n", json);
        string file = Path.Combine(Directory.CreateTempSubdirectory("cn-default-profiles-").FullName, "settings.json");
        try
        {
            File.WriteAllText(file, json);
            var loaded = SettingsLoader.LoadAndValidateSettingsFile(file);
            Assert.Equal(
                JsonSerializer.Serialize(DefaultProfiles.Load(), Options),
                JsonSerializer.Serialize(loaded.Profiles, Options));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }
}
