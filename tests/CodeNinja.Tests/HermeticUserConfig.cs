namespace CodeNinja.Tests;

/// <summary>
/// Points <c>HOME</c> and <c>XDG_CONFIG_HOME</c> at empty <c>home</c> and <c>config</c> directories under a temp root,
/// and puts the original values back on <see cref="Dispose"/> (a variable that was unset is unset again). Without it,
/// <c>Program.Main</c> reads the developer's own user tier (<c>$XDG_CONFIG_HOME/codeninja/settings.json</c>) and
/// <c>~/.claude</c> (hook settings, skills, agents, instructions) (DW-154). A user file that opts Jev in with a literal
/// key, or with a key from a variable other than <c>TYPESAFE_API_KEY</c> (the only one <see cref="HermeticJev"/>
/// removes), would make a test send traffic, and the developer's Claude hooks would run. Both variables are
/// process-wide, so only tests in the non-parallel <c>SequentialCli</c> collection may use this. The caller owns
/// <c>root</c> and deletes it after <see cref="Dispose"/>.
/// </summary>
internal sealed class HermeticUserConfig : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable("HOME");
    private readonly string? _originalConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");

    public HermeticUserConfig(string root)
    {
        Home = Path.Combine(root, "home");
        ConfigHome = Path.Combine(root, "config");
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(ConfigHome);
        Environment.SetEnvironmentVariable("HOME", Home);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", ConfigHome);
    }

    /// <summary>The empty directory <c>HOME</c> points at: <c>root/home</c>.</summary>
    public string Home { get; }

    /// <summary>The empty directory <c>XDG_CONFIG_HOME</c> points at: <c>root/config</c>.</summary>
    public string ConfigHome { get; }

    /// <summary>
    /// The user settings file <c>SettingsLoader</c> resolves while this is the innermost isolation. During a
    /// <c>ProgramHarness.Run</c>, the harness's own isolation shadows it, so a file seeded here is read only by direct
    /// <c>Program.Main</c> calls.
    /// </summary>
    public string UserSettingsPath => Path.Combine(ConfigHome, "codeninja", "settings.json");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOME", _originalHome);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _originalConfigHome);
    }

    /// <summary>
    /// Seeds <paramref name="dev"/> as a developer's own environment and points <c>HOME</c> and <c>XDG_CONFIG_HOME</c>
    /// at it (DW-154). Its user tier would opt Jev in with a literal key, but an unknown key makes it fail to load, and
    /// its <c>~/.claude/settings.json</c> is not JSON: if isolation regresses, a run exits 2 or warns with a path under
    /// <paramref name="dev"/>, and never sends traffic.
    /// </summary>
    internal static void SeedDeveloperEnvironment(string dev)
    {
        Directory.CreateDirectory(Path.Combine(dev, "config", "codeninja"));
        File.WriteAllText(Path.Combine(dev, "config", "codeninja", "settings.json"),
            """{"jev":{"enabled":true,"apiKey":"literal-dev-key"},"devOnlyUnknownKey":true}""");
        Directory.CreateDirectory(Path.Combine(dev, "home", ".claude"));
        File.WriteAllText(Path.Combine(dev, "home", ".claude", "settings.json"), "{ not json");
        Environment.SetEnvironmentVariable("HOME", Path.Combine(dev, "home"));
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(dev, "config"));
    }
}
