using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class DeleteToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cn-delete-" + Guid.NewGuid().ToString("N"));

    public DeleteToolTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static Task<string> Delete(string path) =>
        DeleteTool.ExecuteAsync(new AIFunctionArguments { ["file_path"] = path }, CancellationToken.None);

    [Fact]
    public async Task Delete_ExistingFile_RemovesIt()
    {
        string file = Path.Combine(_dir, "a.txt");
        File.WriteAllText(file, "x");

        string result = await Delete(file);

        Assert.Equal($"Deleted {file}", result);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Delete_MissingFile_ReturnsError()
    {
        string file = Path.Combine(_dir, "missing.txt");

        Assert.Equal($"error: {file} does not exist", await Delete(file));
    }

    [Fact]
    public async Task Delete_Directory_ReturnsError_AndLeavesItUnchanged()
    {
        string sub = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "keep.txt"), "keep");

        string result = await Delete(sub);

        Assert.Equal($"error: {sub} is a directory; Delete removes files only", result);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(sub, "keep.txt")));
    }

    [Fact]
    public async Task Delete_RelativePath_ReturnsError_AndDeletesNothing()
    {
        string file = Path.Combine(_dir, "rel.txt");
        File.WriteAllText(file, "x");

        Assert.Equal("error: file_path must be an absolute path", await Delete("rel.txt"));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Delete_SymlinkToFile_RemovesTheLinkOnly()
    {
        if (OperatingSystem.IsWindows()) return;

        string target = Path.Combine(_dir, "target.txt");
        File.WriteAllText(target, "keep");
        string link = Path.Combine(_dir, "link.txt");
        File.CreateSymbolicLink(link, target);

        Assert.Equal($"Deleted {link}", await Delete(link));
        Assert.Null(new FileInfo(link).LinkTarget);
        Assert.False(File.Exists(link));
        Assert.Equal("keep", File.ReadAllText(target));
    }

    [Fact]
    public async Task Delete_SymlinkToDirectory_RemovesTheLinkOnly()
    {
        if (OperatingSystem.IsWindows()) return;

        string target = Path.Combine(_dir, "dir");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        string link = Path.Combine(_dir, "dirlink");
        Directory.CreateSymbolicLink(link, target);

        Assert.Equal($"Deleted {link}", await Delete(link));
        Assert.False(Directory.Exists(link));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
    }

    [Fact]
    public async Task Delete_DanglingSymlink_RemovesIt()
    {
        if (OperatingSystem.IsWindows()) return;

        string link = Path.Combine(_dir, "dangling.txt");
        File.CreateSymbolicLink(link, Path.Combine(_dir, "gone.txt"));

        Assert.Equal($"Deleted {link}", await Delete(link));
        Assert.Null(new FileInfo(link).LinkTarget);
    }
}
