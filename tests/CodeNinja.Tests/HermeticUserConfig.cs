using CodeNinja.Config;

namespace CodeNinja.Tests;

/// <summary>
/// Points <c>HOME</c> and <c>XDG_CONFIG_HOME</c> at empty <c>home</c> and <c>config</c> directories under a temp root,
/// unsets <c>CODEX_HOME</c> and the <c>HERDR_*</c> variables (inside a Herdr pane an interactive REPL would report into
/// it), and puts the original values back on <see cref="Dispose"/> (a variable that was unset is unset again). Without it, <c>Program.Main</c> reads the developer's own user tier
/// (<c>$XDG_CONFIG_HOME/codeninja/settings.json</c>) and <c>~/.claude</c> (hook settings, skills, agents, instructions)
/// (DW-154), and <c>codeninja login</c> reads the developer's Codex CLI sign-in in <c>$CODEX_HOME</c> or
/// <c>~/.codex</c>; while this is active, the Codex folder is <see cref="Home"/>'s <c>.codex</c>. A user file that opts
/// Jev in with a literal key, or with a key from a variable other than <c>TYPESAFE_API_KEY</c> (the only one
/// <see cref="HermeticJev"/> removes), would make a test send traffic, and the developer's Claude hooks would run. The
/// variables are process-wide, so only tests in the non-parallel <c>SequentialCli</c> collection may use this. The
/// caller owns <c>root</c> and deletes it after <see cref="Dispose"/>.
/// </summary>
internal sealed class HermeticUserConfig : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable("HOME");
    private readonly string? _originalConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
    private readonly string? _originalCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
    private readonly Dictionary<string, string?> _originalHerdr =
        HerdrSettings.PaneVariables.ToDictionary(name => name, Environment.GetEnvironmentVariable);

    public HermeticUserConfig(string root)
    {
        Home = Path.Combine(root, "home");
        ConfigHome = Path.Combine(root, "config");
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(ConfigHome);
        Environment.SetEnvironmentVariable("HOME", Home);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", ConfigHome);
        Environment.SetEnvironmentVariable("CODEX_HOME", null);
        foreach (var name in HerdrSettings.PaneVariables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }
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

    /// <summary>The Codex CLI folder <c>codeninja login</c> reads while this is the innermost isolation: <c>root/home/.codex</c>.</summary>
    public string CodexHome => Path.Combine(Home, ".codex");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOME", _originalHome);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _originalConfigHome);
        Environment.SetEnvironmentVariable("CODEX_HOME", _originalCodexHome);
        foreach (var (name, value) in _originalHerdr)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }
}
