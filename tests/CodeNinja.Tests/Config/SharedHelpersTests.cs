using System.Text;
using CodeNinja.Config;
using CodeNinja.Utilities;

namespace CodeNinja.Tests.Config;

/// <summary>The small shared Config helpers: AtomicFile's mode handling and create-only publication, and DisplayText.</summary>
public sealed class SharedHelpersTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-shared-helpers-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void AtomicFileReplace_TakesTheTargetsMode_AndOwnerOnlyTempsStartPrivate()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_root, "settings.json");
        File.WriteAllText(target, "old");
        File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        var temp = AtomicFile.TempPathBeside(target);

        AtomicFile.WriteNew(temp, Encoding.UTF8.GetBytes("new"), true);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(temp));
        AtomicFile.Replace(temp, target);

        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(target));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void AtomicFilePublishNew_PublishesWhenFree_AndKeepsAnExistingTarget()
    {
        var target = Path.Combine(_root, "settings.json");
        var temp = AtomicFile.TempPathBeside(target);

        AtomicFile.WriteNew(temp, "new"u8);
        Assert.True(AtomicFile.PublishNew(temp, target));
        AtomicFile.TryDelete(temp);
        Assert.Equal("new", File.ReadAllText(target));

        var second = AtomicFile.TempPathBeside(target);
        AtomicFile.WriteNew(second, "other"u8);
        Assert.False(AtomicFile.PublishNew(second, target));
        AtomicFile.TryDelete(second);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public void DisplayTextSafe_ReturnsPrintableAsciiUnchanged_AndStillReplacesTheRest()
    {
        const string ascii = "profile ~name~ {ok}";
        Assert.Same(ascii, DisplayText.Safe(ascii));
        Assert.Equal("a b_c", DisplayText.Safe("a\nb\u200Bc"));
        Assert.Equal("tab_x", DisplayText.Safe("tab\tx"));
        Assert.Equal("čžš 😀", DisplayText.Safe("čžš 😀"));
    }
}
