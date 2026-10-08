using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// FR26 settings: <c>context.warnPercent</c> and profile <c>contextWindow</c> validation, merging, old settings files,
/// and the built-in windows.
/// </summary>
public sealed class ContextSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-context-settings-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string json)
    {
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        return path;
    }

    private Settings LoadFile(string json) => SettingsLoader.LoadAndValidateSettingsFile(Write(json));

    private SettingsValidationException Rejected(string json) =>
        Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(Write(json)));

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData("\"x\"")]
    [InlineData("\"128000\"")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("3000000000")]
    public void ContextWindow_NotAPositiveInteger_IsAnErrorNamingTheKey(string value)
    {
        var ex = Rejected($$"""{ "profiles": { "p": { "modelId": "m", "contextWindow": {{value}} } } }""");
        Assert.Equal("profiles.p.contextWindow", ex.Key);
        Assert.Contains("Error in settings file", ex.Message);
        Assert.Contains("(key 'profiles.p.contextWindow')", ex.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(128_000)]
    [InlineData(int.MaxValue)]
    public void ContextWindow_PositiveInteger_Loads(int window)
    {
        var settings = LoadFile($$"""{ "profiles": { "p": { "modelId": "m", "contextWindow": {{window}} } } }""");
        Assert.Equal(window, settings.Profiles!["p"].ContextWindow);
    }

    // Story 14.3: loopLimit is validated like contextWindow; Story 13.1 enforces it.
    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"3\"")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("3000000000")]
    public void LoopLimit_NotAPositiveInteger_IsAnErrorNamingTheKey(string value)
    {
        var ex = Rejected($$"""{ "profiles": { "p": { "modelId": "m", "loopLimit": {{value}} } } }""");
        Assert.Equal("profiles.p.loopLimit", ex.Key);
        Assert.Contains("Error in settings file", ex.Message);
        Assert.Contains("(key 'profiles.p.loopLimit')", ex.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(int.MaxValue)]
    public void LoopLimit_PositiveInteger_Loads_AndSurvivesProfileResolution(int limit)
    {
        var settings = LoadFile($$"""{ "profiles": { "p": { "modelId": "m", "loopLimit": {{limit}} } } }""");
        Assert.Equal(limit, settings.Profiles!["p"].LoopLimit);
        Assert.Equal(limit, ProfileResolver.ResolveProfile(settings, "p").LoopLimit);
    }

    [Fact]
    public void LoopLimit_IsUnsetUnlessAProfileSetsIt()
    {
        Assert.Null(LoadFile("""{ "profiles": { "p": { "modelId": "m" } } }""").Profiles!["p"].LoopLimit);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("101")]
    [InlineData("-1")]
    [InlineData("\"60\"")]
    [InlineData("60.5")]
    [InlineData("null")]
    [InlineData("false")]
    public void WarnPercent_OutsideOneToHundred_IsAnErrorNamingTheKey(string value)
    {
        var ex = Rejected($$"""{ "context": { "warnPercent": {{value}} } }""");
        Assert.Equal("context.warnPercent", ex.Key);
        Assert.Contains("(key 'context.warnPercent')", ex.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(60)]
    [InlineData(100)]
    public void WarnPercent_FromOneToHundred_Loads(int percent)
    {
        Assert.Equal(percent, LoadFile($$"""{ "context": { "warnPercent": {{percent}} } }""").Context!.WarnPercent);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("101")]
    [InlineData("1.5")]
    [InlineData("\"80\"")]
    [InlineData("null")]
    public void HandoffPercent_OutsideOneToHundred_IsAnErrorNamingTheKey(string value)
    {
        var ex = Rejected($$"""{ "context": { "handoffPercent": {{value}} } }""");
        Assert.Equal("context.handoffPercent", ex.Key);
        Assert.Contains("Expected an integer from 1 to 100", ex.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(80)]
    [InlineData(100)]
    public void HandoffPercent_FromOneToHundred_Loads(int percent)
    {
        Assert.Equal(percent, LoadFile($$"""{ "context": { "handoffPercent": {{percent}} } }""").Context!.HandoffPercent);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("101")]
    [InlineData("2.5")]
    [InlineData("\"3\"")]
    [InlineData("true")]
    public void MaxHandoffs_OutsideZeroToHundred_IsAnErrorNamingTheKey(string value)
    {
        var ex = Rejected($$"""{ "context": { "maxHandoffs": {{value}} } }""");
        Assert.Equal("context.maxHandoffs", ex.Key);
        Assert.Contains("Expected an integer from 0 to 100", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(100)]
    public void MaxHandoffs_FromZeroToHundred_Loads(int count)
    {
        Assert.Equal(count, LoadFile($$"""{ "context": { "maxHandoffs": {{count}} } }""").Context!.MaxHandoffs);
    }

    [Fact]
    public void HandoffDefaults_Are80And3()
    {
        Assert.Equal(80, ContextSettings.DefaultHandoffPercent);
        Assert.Equal(3, ContextSettings.DefaultMaxHandoffs);
        var empty = LoadFile("""{ "context": {} }""").Context!;
        Assert.Null(empty.HandoffPercent);
        Assert.Null(empty.MaxHandoffs);
    }

    [Fact]
    public void Merge_HandoffKeysMergeKeyByKey_HigherWins()
    {
        var lower = new Settings(Context: new ContextSettings(WarnPercent: 70, HandoffPercent: 85, MaxHandoffs: 2));

        var merged = SettingsLoader.MergeSettings(lower, new Settings(Context: new ContextSettings(MaxHandoffs: 0))).Context!;
        Assert.Equal(new ContextSettings(70, 85, 0), merged);
        merged = SettingsLoader.MergeSettings(lower, new Settings(Context: new ContextSettings(HandoffPercent: 50))).Context!;
        Assert.Equal(new ContextSettings(70, 50, 2), merged);
    }

    [Fact]
    public void UnknownKeyUnderContext_IsAnError()
    {
        Assert.Equal("context.foo", Rejected("""{ "context": { "foo": 1 } }""").Key);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    public void ContextThatIsNotAnObject_IsAnError(string value)
    {
        Assert.Equal("context", Rejected($$"""{ "context": {{value}} }""").Key);
    }

    [Fact]
    public void EmptyContextObject_LoadsWithoutAValue()
    {
        Assert.Null(LoadFile("""{ "context": {} }""").Context!.WarnPercent);
    }

    [Fact]
    public void DefaultWarnPercent_Is60()
    {
        Assert.Equal(60, ContextSettings.DefaultWarnPercent);
    }

    [Fact]
    public void OldSettings_WithoutContextOrWindows_Load_AndWarnAt60()
    {
        string project = Path.Combine(_root, "project");
        string xdg = Path.Combine(_root, "xdg");
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), """
            {
                "defaultProfile": "old",
                "profiles": { "old": { "modelId": "m", "provider": { "endpoint": "https://e.example.com", "apiKey": "k" } } },
                "tools": { "maxResultChars": 20000 }
            }
            """);

        var settings = SettingsLoader.Load(project, null, xdg, home);

        Assert.Null(settings.Profiles!["old"].ContextWindow);
        Assert.Null(settings.Context);
        Assert.Equal(60, settings.Context?.WarnPercent ?? ContextSettings.DefaultWarnPercent);
    }

    [Fact]
    public void Merge_ContextMergesKeyByKey_HigherWins()
    {
        var lower = new Settings(Context: new ContextSettings(WarnPercent: 70));

        Assert.Equal(50, SettingsLoader.MergeSettings(lower, new Settings(Context: new ContextSettings(50))).Context!.WarnPercent);
        Assert.Equal(70, SettingsLoader.MergeSettings(lower, new Settings(Context: new ContextSettings())).Context!.WarnPercent);
        Assert.Equal(70, SettingsLoader.MergeSettings(lower, new Settings()).Context!.WarnPercent);
        Assert.Equal(50, SettingsLoader.MergeSettings(new Settings(), new Settings(Context: new ContextSettings(50))).Context!.WarnPercent);
        Assert.Null(SettingsLoader.MergeSettings(new Settings(), new Settings()).Context);
    }

    [Fact]
    public void Layers_ContextFromUserSettingsSurvivesAnEmptyProjectContext()
    {
        string project = Path.Combine(_root, "project");
        string xdg = Path.Combine(_root, "xdg");
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(xdg, "codeninja"));
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(xdg, "codeninja", "settings.json"), """{ "context": { "warnPercent": 70 } }""");
        File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), """{ "context": {} }""");
        Assert.Equal(70, SettingsLoader.Load(project, null, xdg, home).Context!.WarnPercent);

        File.WriteAllText(Path.Combine(project, ".codeninja", "settings.local.json"), """{ "context": { "warnPercent": 45 } }""");
        Assert.Equal(45, SettingsLoader.Load(project, null, xdg, home).Context!.WarnPercent);
    }

    [Fact]
    public void ProfileOverrideWithoutContextWindow_HasNone()
    {
        string project = Path.Combine(_root, "project");
        string xdg = Path.Combine(_root, "xdg");
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), """
            { "profiles": { "GLM-5.3": { "modelId": "glm-5.3", "provider": { "endpoint": "https://e.example.com", "apiKey": "k" } } } }
            """);

        var settings = SettingsLoader.Load(project, null, xdg, home);

        Assert.Null(settings.Profiles!["GLM-5.3"].ContextWindow);
        // The other built-in profiles keep theirs.
        Assert.Equal(1_048_576, settings.Profiles[BuiltInProfiles.FireworksGlm53].ContextWindow);
    }

    public static TheoryData<string, int> BuiltInWindows => new()
    {
        { "GLM-5.3", 1_000_000 },
        { "glm-5.3", 1_000_000 },
        { "DeepSeek-V4.1-Flash", 1_000_000 },
        { "deepseek-v4.1-flash", 1_000_000 },
        { "deepseek-flash", 1_000_000 },
        { "Kimi K3", 1_048_576 },
        { "kimi-k3", 1_048_576 },
        { "Qwen3.8", 1_000_000 },
        { "qwen3.8", 1_000_000 },
        { "fireworks/glm-5.3", 1_048_576 },
        { "fireworks/deepseek-v4.1-flash", 1_048_576 },
        { "fireworks/kimi-k3", 1_048_576 },
        { "fireworks/qwen3.8", 262_144 },
        { "chatgpt/gpt-6.1-sol", 272_000 },
        { "Claude Opus 5.5", 1_000_000 },
        { "claude-opus-5-5", 1_000_000 },
        { "Claude Fable 5.1", 1_000_000 },
        { "claude-fable-5-1", 1_000_000 },
        { "Claude Sonnet 5.5", 1_000_000 },
        { "claude-sonnet-5-5", 1_000_000 },
        { "Claude Haiku 5.5", 1_000_000 },
        { "claude-haiku-5-5", 1_000_000 }
    };

    [Theory]
    [MemberData(nameof(BuiltInWindows))]
    public void EveryBuiltInProfileAndAlias_HasItsDocumentedWindow(string name, int window)
    {
        Assert.Equal(window, BuiltInProfiles.GetBuiltInProfiles()[name].ContextWindow);
        Assert.Equal(window, BuiltInProfiles.GetDefaultSettings().Profiles![name].ContextWindow);
    }

    [Fact]
    public void LoadedBuiltInSettings_HaveTheDocumentedWindows()
    {
        string project = Path.Combine(_root, "project");
        string home = Path.Combine(_root, "home");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(home);

        var profiles = SettingsLoader.Load(project, null, Path.Combine(_root, "xdg"), home).Profiles!;

        foreach (var row in BuiltInWindows)
        {
            Assert.Equal((int)row[1], profiles[(string)row[0]].ContextWindow);
        }
    }

    [Fact]
    public void NoBuiltInProfileIsWithoutAWindow()
    {
        var profiles = BuiltInProfiles.GetBuiltInProfiles();
        var documented = BuiltInWindows.Select(row => (string)row[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(profiles, entry =>
        {
            Assert.Contains(entry.Key, documented);
            Assert.NotNull(entry.Value.ContextWindow);
        });
    }

    [Fact]
    public void ResolvingAProfileKeepsItsWindow()
    {
        var profile = new Profile(ModelId: "m", Provider: new ProviderSettings("https://e.example.com", "k"), ContextWindow: 128_000);
        Assert.Equal(128_000, ProfileResolver.ResolveProfile(profile, "p").ContextWindow);
    }
}
