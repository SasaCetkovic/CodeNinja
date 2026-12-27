using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

[Collection("SequentialCli")]
public class UserConfigPathTests
{
    // DW-193: neither a relative override nor the host's XDG_CONFIG_HOME trumps an explicit home.
    [Theory]
    [InlineData("relative/config")]
    [InlineData("./config")]
    [InlineData("~/config")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void ResolveUserConfigPath_RelativeOrBlankOverride_FallsBackToHomeConfig(string? xdgOverride)
    {
        var home = Path.Combine(HermeticUserConfig.HostRoot, "explicit-home");
        Assert.Equal(Path.Combine(home, ".config", "codeninja", "settings.json"),
            SettingsLoader.ResolveUserConfigPath(xdgOverride, userHomeOverride: home));
    }

    [Fact]
    public void ResolveUserConfigPath_FullyQualifiedOverride_WinsOverHomeAndEnvironment()
    {
        var config = Path.Combine(HermeticUserConfig.HostRoot, "explicit-config");
        var home = Path.Combine(HermeticUserConfig.HostRoot, "explicit-home");
        Assert.Equal(Path.Combine(config, "codeninja", "settings.json"),
            SettingsLoader.ResolveUserConfigPath(config, userHomeOverride: home));
    }
}
