using CodeNinja.Config;
using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

/// <summary>
/// Logging probes a path for writing before returning it. Inject the test home before that probe.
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
        var decoy = Directory.CreateDirectory(Path.Combine(_root, "decoy")).FullName;
        Environment.SetEnvironmentVariable("HOME", decoy);
        if (OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("USERPROFILE", decoy);
        var options = new FileLogOptions();

        Assert.Null(options.Configure(new LoggingSettings(File: "~/logs/cn.log")));

        Assert.Equal(Path.Combine(_user.Home, "logs", "cn.log"), options.FilePath);
        Assert.True(File.Exists(options.FilePath));
        Assert.Empty(Directory.EnumerateFileSystemEntries(decoy));
    }
}
