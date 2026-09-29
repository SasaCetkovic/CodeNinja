using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class WriteToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cn-write-" + Guid.NewGuid().ToString("N"));

    public WriteToolTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static AIFunctionArguments Args(params (string Key, object? Value)[] pairs)
    {
        var args = new AIFunctionArguments();
        foreach (var (k, v) in pairs) args[k] = v;
        return args;
    }

    [Fact]
    public async Task Write_NewFileInMissingDirectory_CreatesParentsAndWritesUtf8WithoutBom()
    {
        string file = Path.Combine(_dir, "a", "b", "new.txt");

        string result = await WriteTool.ExecuteAsync(Args(("file_path", file), ("content", "héllo\n")), CancellationToken.None);

        Assert.Equal($"File created successfully at: {file}", result);
        Assert.Equal("héllo\n"u8.ToArray(), File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Write_ExistingFile_Overwrites()
    {
        string file = Path.Combine(_dir, "existing.txt");
        File.WriteAllText(file, "old content that is longer");

        string result = await WriteTool.ExecuteAsync(Args(("file_path", file), ("content", "new")), CancellationToken.None);

        Assert.Equal($"The file {file} has been updated successfully.", result);
        Assert.Equal("new", File.ReadAllText(file));
    }

    [Fact]
    public async Task Write_PathIsDirectory_ReturnsErrorAndLeavesItUnchanged()
    {
        string sub = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "keep.txt"), "keep");

        string result = await WriteTool.ExecuteAsync(Args(("file_path", sub), ("content", "x")), CancellationToken.None);

        Assert.Equal($"error: {sub} is a directory", result);
        Assert.True(Directory.Exists(sub));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(sub, "keep.txt")));
    }

    [Fact]
    public async Task Write_RelativePath_ReturnsError_AndWritesNothing()
    {
        string result = await WriteTool.ExecuteAsync(Args(("file_path", "rel/x.txt"), ("content", "x")), CancellationToken.None);

        Assert.Equal("error: file_path must be an absolute path", result);
        Assert.False(File.Exists(Path.GetFullPath("rel/x.txt")));
    }
}
