using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// <see cref="SettingsLoader.ResolveUserConfigPath"/> and the paths derived from it. These tests set the process-wide
/// <c>XDG_CONFIG_HOME</c>, which <c>HermeticUserConfig</c> captures and restores for the CLI tests, so the class runs
/// in the <c>SequentialCli</c> collection and never in parallel with them.
/// </summary>
[Collection("SequentialCli")]
public class UserConfigPathTests
{
    [Fact]
    public void ResolveUserConfigPath_IgnoresEnvXdgConfigHome_WhenUserHomeOverrideProvided()
    {
        string? originalEnv = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/custom/env/xdg");
            string customHome = "/my/custom/home";

            string resolved = SettingsLoader.ResolveUserConfigPath(xdgConfigHomeOverride: null, userHomeOverride: customHome);

            Assert.Equal(Path.Combine(customHome, ".config", "codeninja", "settings.json"), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", originalEnv);
        }
    }

    // DW-193: an XDG config home that is not fully qualified is ignored like an unset one.
    [Theory]
    [InlineData("relative/config")]
    [InlineData("./config")]
    [InlineData("~/config")]
    [InlineData("")]
    [InlineData(" ")]
    public void ResolveUserConfigPath_RelativeOrBlankOverride_FallsBackToHomeConfig(string xdgOverride)
    {
        string? originalEnv = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/custom/env/xdg");

            string resolved = SettingsLoader.ResolveUserConfigPath(xdgOverride, userHomeOverride: "/home/u");

            Assert.Equal(Path.Combine("/home/u", ".config", "codeninja", "settings.json"), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", originalEnv);
        }
    }

    [Fact]
    public void ResolveUserConfigPath_RelativeOverride_DoesNotConsultEnvXdgConfigHome()
    {
        string? originalEnv = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/custom/env/xdg");

            string resolved = SettingsLoader.ResolveUserConfigPath("relative/config");

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.Equal(Path.Combine(home, ".config", "codeninja", "settings.json"), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", originalEnv);
        }
    }

    [Fact]
    public void ResolveUserConfigPath_RelativeEnvXdgConfigHome_FallsBackToUserProfileConfig()
    {
        string? originalEnv = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "relative/config");

            string resolved = SettingsLoader.ResolveUserConfigPath();

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.Equal(Path.Combine(home, ".config", "codeninja", "settings.json"), resolved);
            Assert.DoesNotContain("relative", resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", originalEnv);
        }
    }

    [Fact]
    public void ResolveUserConfigPath_AbsoluteOverrideOrEnv_IsUsed()
    {
        string? originalEnv = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/xdg");
            string expected = Path.Combine("/xdg", "codeninja", "settings.json");

            Assert.Equal(expected, SettingsLoader.ResolveUserConfigPath());

            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/other");
            Assert.Equal(expected, SettingsLoader.ResolveUserConfigPath("/xdg", userHomeOverride: "/home/u"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", originalEnv);
        }
    }

    // DW-193: the user prompt folder follows the same fallback as the user settings path.
    [Fact]
    public void PromptPathsUserDirectory_RelativeXdgConfigHome_FallsBackToHomeConfig()
    {
        Assert.Equal(Path.Combine("/home/u", ".config", "codeninja", "prompts"),
            PromptPaths.UserDirectory("relative/config", "/home/u"));
    }
}
