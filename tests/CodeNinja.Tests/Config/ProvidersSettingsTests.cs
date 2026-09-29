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
