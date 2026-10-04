using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

public class ProvidersSettingsTests
{
    private static string WriteTemp(string json)
    {
        string file = Path.GetTempFileName();
        File.WriteAllText(file, json);
        return file;
    }

    private static Settings Load(string json)
    {
        string file = WriteTemp(json);
        try
        {
            return SettingsLoader.LoadAndValidateSettingsFile(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void MaxRepairs_Loads()
    {
        var settings = Load("""{ "providers": { "maxRepairs": 3 } }""");
        Assert.Equal(3, settings.Providers!.MaxRepairs);
    }

    [Fact]
    public void MaxRepairs_Zero_IsAllowed()
    {
        var settings = Load("""{ "providers": { "maxRepairs": 0 } }""");
        Assert.Equal(0, settings.Providers!.MaxRepairs);
    }

    [Fact]
    public void DefaultMaxRepairs_IsTwo()
    {
        Assert.Equal(2, ProvidersSettings.DefaultMaxRepairs);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"2\"")]
    [InlineData("true")]
    public void MaxRepairs_NotNonNegativeInteger_ThrowsNamingKey(string value)
    {
        string file = WriteTemp($$"""{ "providers": { "maxRepairs": {{value}} } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal("providers.maxRepairs", ex.Key);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void UnknownKeyUnderProviders_Throws()
    {
        string file = WriteTemp("""{ "providers": { "openai": { "endpoint": "https://x" } } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal("providers.openai", ex.Key);
        }
        finally
        {
            File.Delete(file);
        }
    }

    // Story 14.2: provider.auth, the profile value for the ChatGPT sign-in.

    [Theory]
    [InlineData("responses")]
    [InlineData("Responses")]
    [InlineData("RESPONSES")]
    public void ProviderAuth_ChatGptWithResponsesProtocol_Loads(string protocol)
    {
        var settings = Load($$"""
            { "profiles": { "sub": { "modelId": "m", "protocol": "{{protocol}}", "provider": { "auth": "chatgpt" } } } }
            """);

        var profile = settings.Profiles!["sub"];
        Assert.Equal(ProviderSettings.ChatGptAuth, profile.Provider!.Auth);
        Assert.Equal("chatgpt", ProviderSettings.ChatGptAuth);
        Assert.Null(profile.Provider.Endpoint);
        Assert.Equal(protocol, profile.Protocol);
    }

    [Fact]
    public void ProviderAuth_WithAnEndpoint_Loads_AndSurvivesProfileResolution()
    {
        var settings = Load("""
            { "profiles": { "sub": { "modelId": "m", "protocol": "responses",
                "provider": { "endpoint": "https://proxy.example.com/codex", "auth": "chatgpt" } } } }
            """);

        var resolved = ProfileResolver.ResolveProfile(settings.Profiles!["sub"], "sub");

        Assert.Equal("chatgpt", resolved.Provider!.Auth);
        Assert.Equal("https://proxy.example.com/codex", resolved.Provider.Endpoint);
        Assert.Null(resolved.Provider.ApiKey);
    }

    [Theory]
    [InlineData("""{ "protocol": "responses", "apiKey": "k" }""")]
    [InlineData("""{ "protocol": "responses", "provider": { "endpoint": "https://e.example.com/v1", "apiKey": "k" } }""")]
    [InlineData("""{ "protocol": "responses" }""")]
    public void ResponsesProfile_WithoutProviderAuth_Loads_AndHasNoAuth(string profile)
    {
        var settings = Load($$"""{ "profiles": { "p": {{profile}} } }""");

        Assert.Null(settings.Profiles!["p"].Provider?.Auth);
    }

    [Theory]
    // Another value: the only one is chatgpt, matched exactly.
    [InlineData("""{ "protocol": "responses", "provider": { "auth": "google" } }""", "'google' is not supported")]
    [InlineData("""{ "protocol": "responses", "provider": { "auth": "ChatGPT" } }""", "'ChatGPT' is not supported")]
    [InlineData("""{ "protocol": "responses", "provider": { "auth": "" } }""", "'' is not supported")]
    // The sign-in needs the Responses protocol in the same profile.
    [InlineData("""{ "protocol": "chat-completions", "provider": { "auth": "chatgpt" } }""", "needs protocol 'responses'")]
    [InlineData("""{ "provider": { "auth": "chatgpt" } }""", "needs protocol 'responses'")]
    [InlineData("""{ "provider": { "auth": "chatgpt" }, "protocol": "anthropic" }""", "needs protocol 'responses'")]
    // The sign-in replaces the API key, wherever the profile sets one.
    [InlineData("""{ "protocol": "responses", "apiKey": "k", "provider": { "auth": "chatgpt" } }""", "remove 'apiKey'")]
    [InlineData("""{ "protocol": "responses", "provider": { "auth": "chatgpt", "apiKey": "k" } }""", "remove 'provider.apiKey'")]
    [InlineData("""{ "protocol": "responses", "provider": { "apiKey": "${OPENAI_API_KEY}", "auth": "chatgpt" } }""", "remove 'provider.apiKey'")]
    public void ProviderAuth_WrongValueOrCombination_ThrowsNamingFileAndKey(string profile, string expected)
    {
        string file = WriteTemp($$"""{ "profiles": { "sub": {{profile}} } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal("profiles.sub.provider.auth", ex.Key);
            Assert.Equal(file, ex.FilePath);
            Assert.Contains(expected, ex.Message);
            Assert.Contains(file, ex.Message);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("true")]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("""["chatgpt"]""")]
    public void ProviderAuth_NotAString_ThrowsNamingKey(string value)
    {
        string file = WriteTemp($$"""{ "profiles": { "sub": { "protocol": "responses", "provider": { "auth": {{value}} } } } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal("profiles.sub.provider.auth", ex.Key);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Merge_HigherNonNullWins_NullKeepsLower()
    {
        var lower = new Settings(Providers: new ProvidersSettings(MaxRepairs: 4));

        Assert.Equal(1, SettingsLoader.MergeSettings(lower, new Settings(Providers: new ProvidersSettings(MaxRepairs: 1))).Providers!.MaxRepairs);
        Assert.Equal(4, SettingsLoader.MergeSettings(lower, new Settings(Providers: new ProvidersSettings())).Providers!.MaxRepairs);
        Assert.Equal(4, SettingsLoader.MergeSettings(lower, new Settings()).Providers!.MaxRepairs);
        Assert.Equal(0, SettingsLoader.MergeSettings(lower, new Settings(Providers: new ProvidersSettings(MaxRepairs: 0))).Providers!.MaxRepairs);
    }
}
