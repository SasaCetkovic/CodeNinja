using CodeNinja.Utilities;

namespace CodeNinja.Tests.Utilities;

/// <summary>The relay's owner-only folder: where it goes on macOS and Linux, and that a new one is the user's alone.</summary>
public sealed class PrivateRuntimeFolderTests
{
    [Theory]
    [InlineData(true, "/run/user/501", "/var/folders/ab/T/", "/var/folders/ab/T")]
    [InlineData(false, "/run/user/1000", "/tmp/", "/run/user/1000")]
    [InlineData(false, null, "/tmp/", "/tmp/codeninja-1000")]
    [InlineData(false, "", "/tmp/", "/tmp/codeninja-1000")]
    [InlineData(false, "relative/dir", "/tmp/", "/tmp/codeninja-1000")]
    public void BaseFolder_IsTmpdirOnMacOs_ElseTheRuntimeDir_ElseAUserFolderInTmp(bool macOS, string? runtimeDir, string temp, string expected)
    {
        Assert.Equal(expected, PrivateRuntimeFolder.BaseFolder(macOS, name => name == "XDG_RUNTIME_DIR" ? runtimeDir : null, temp, () => 1000));
    }

    [Fact]
    public void Create_RejectsWindows_ElseMakesANewOwnerOnlyFolderWithAShortName()
    {
        if (OperatingSystem.IsWindows())
        {
            var error = Assert.Throws<PlatformNotSupportedException>(PrivateRuntimeFolder.Create);
            Assert.Equal("Unix sockets in a private folder need macOS or Linux", error.Message);
            return;
        }

        string folder = PrivateRuntimeFolder.Create();
        try
        {
            Assert.Matches("^cn-[0-9a-f]{8}$", Path.GetFileName(folder));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
            Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
            // A socket path in it stays within macOS's 103 bytes.
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(Path.Combine(folder, "r.sock")) <= 103);
            string other = PrivateRuntimeFolder.Create();
            PrivateRuntimeFolder.TryDelete(other);
            Assert.NotEqual(folder, other);
        }
        finally
        {
            PrivateRuntimeFolder.TryDelete(folder);
        }

        Assert.False(Directory.Exists(folder));
    }
}
