using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// <see cref="SettingsLoader.ResolveUserConfigPath"/>. The test sets the process-wide <c>XDG_CONFIG_HOME</c>, which
/// <c>HermeticUserConfig</c> captures and restores for the CLI tests, so the class runs in the <c>SequentialCli</c>
/// collection and never in parallel with them.
/// </summary>
[Collection("SequentialCli")]
public class UserConfigPathTests
{
    // DW-193: an XDG config home that is not fully qualified is ignored like an unset one; an absolute one is used.
    [Theory]
    [InlineData("relative/config", null)]
    [InlineData("./config", null)]
    [InlineData("~/config", null)]
    [InlineData("", null)]
    [InlineData(" ", null)]
    [InlineData("/xdg", "/xdg")]
    public void ResolveUserConfigPath_RelativeOrBlankOverride_FallsBackToHomeConfig(string xdgOverride, string? configHome)
    {
        string? originalEnv = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/custom/env/xdg");

            string resolved = SettingsLoader.ResolveUserConfigPath(xdgOverride, userHomeOverride: "/home/u");

            Assert.Equal(Path.Combine(configHome ?? Path.Combine("/home/u", ".config"), "codeninja", "settings.json"), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", originalEnv);
        }
    }
}
