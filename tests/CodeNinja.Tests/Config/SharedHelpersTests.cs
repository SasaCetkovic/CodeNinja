using System.Text;
using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>The small shared Config helpers: JsonText, ProjectPaths, AtomicFile and DisplayText.</summary>
public sealed class SharedHelpersTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-shared-helpers-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void JsonTextRelaxed_KeepsNonAsciiAndMarkup_AndEscapesLineBreaks()
    {
        Assert.Equal("\"<b>č & 'x'\\n</b>\"", System.Text.Json.JsonSerializer.Serialize("<b>č & 'x'\n</b>", JsonText.Relaxed));
    }

    [Theory]
    [InlineData("/r/p", "/r/p", "")]
    [InlineData("/r/p", "/r/p/a/b.txt", "a/b.txt")]
    [InlineData("/r/p", "/r/p/", "")]
    [InlineData("/r/p", "/r/other/b.txt", null)]
    [InlineData("/r/p", "/r/p2/b.txt", null)]
    [InlineData("/r/p", "/r", null)]
    [InlineData("/r/p", "/r/p/../q", null)]
    public void ProjectPathsTryRelative_IsSlashSeparated_EmptyForTheRoot_NullOutside(string root, string path, string? expected)
    {
        Assert.Equal(expected, ProjectPaths.TryRelative(root, path));
    }

    [Fact]
    public void ProjectPathsComparer_IsOrdinal_OffWindows()
    {
        Assert.Equal(OperatingSystem.IsWindows(), ProjectPaths.IgnoreCase);
        Assert.Equal(!OperatingSystem.IsWindows(), !ProjectPaths.Comparer.Equals("A", "a"));
    }

    [Fact]
    public void AtomicFilePublishNew_PublishesWhenFree_AndKeepsAnExistingTarget()
    {
        var target = Path.Combine(_root, "settings.json");
        var temp = AtomicFile.TempPathBeside(target);
        Assert.StartsWith(Path.Combine(_root, ".settings.json."), temp);
        Assert.EndsWith(".tmp", temp);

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
    public void AtomicFileWriteNew_RefusesAnExistingFile()
    {
        var path = Path.Combine(_root, "x");
        File.WriteAllText(path, "old");

        Assert.Throws<IOException>(() => AtomicFile.WriteNew(path, "new"u8));
        Assert.Equal("old", File.ReadAllText(path));
    }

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
    public void AtomicFileIsFileSystemFailure_CoversTheFileSystemExceptions()
    {
        Assert.True(AtomicFile.IsFileSystemFailure(new IOException()));
        Assert.True(AtomicFile.IsFileSystemFailure(new UnauthorizedAccessException()));
        Assert.True(AtomicFile.IsFileSystemFailure(new NotSupportedException()));
        Assert.True(AtomicFile.IsFileSystemFailure(new System.Security.SecurityException()));
        Assert.False(AtomicFile.IsFileSystemFailure(new InvalidOperationException()));
        AtomicFile.TryDelete(Path.Combine(_root, "missing", "file"));
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("  padded  ", "padded")]
    [InlineData("a\nb", "a b")]
    [InlineData(" a \r\n\r\n  b \r c ", "a b c")]
    [InlineData("\n \n", "")]
    [InlineData("", "")]
    public void DisplayTextOneLine_JoinsTrimmedNonBlankLines(string text, string expected)
    {
        Assert.Equal(expected, DisplayText.OneLine(text));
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
