using CodeNinja.Config;
using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

/// <summary>
/// <see cref="FileLogOptions"/>'s leading <c>~/</c>: the home folder. It probes the file when the settings apply, so the
/// test points <c>HOME</c> at a temp folder through <see cref="HermeticUserConfig"/>, which only the non-parallel
/// <c>SequentialCli</c> collection may use.
/// </summary>
[Collection("SequentialCli")]
public sealed class FileLogOptionsHomeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-file-log-home-").FullName;
    private readonly HermeticUserConfig _user;

    public FileLogOptionsHomeTests()
    {
        _user = new HermeticUserConfig(_root);
    }

    public void Dispose()
    {
        _user.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void ALeadingTilde_IsTheHomeFolder_WhoseFileIsCreatedWhenTheSettingsApply()
    {
        var options = new FileLogOptions();

        Assert.Null(options.Configure(new LoggingSettings(File: "~/logs/cn.log")));

        Assert.Equal(Path.Combine(_user.Home, "logs", "cn.log"), options.FilePath);
        Assert.True(File.Exists(options.FilePath));
    }
}
