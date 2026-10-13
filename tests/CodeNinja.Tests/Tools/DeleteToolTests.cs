using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class DeleteToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cn-delete-" + Guid.NewGuid().ToString("N"));

    public DeleteToolTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static async Task<string> Delete(string path) =>
        Assert.IsType<string>(await DeleteTool.Create().InvokeAsync(new AIFunctionArguments { ["file_path"] = path }, CancellationToken.None));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_SymlinkToDirectory_RemovesTheLinkOnly(bool toDirectory)
    {
        if (OperatingSystem.IsWindows()) return;

        string target = Path.Combine(_dir, "target");
        string kept = toDirectory ? Path.Combine(target, "keep.txt") : target;
        if (toDirectory) Directory.CreateDirectory(target);
        File.WriteAllText(kept, "keep");
        string link = Path.Combine(_dir, "link");
        if (toDirectory) Directory.CreateSymbolicLink(link, target);
        else File.CreateSymbolicLink(link, target);

        string result = await Delete(link);

        Assert.False(result.StartsWith("error:", StringComparison.Ordinal), result);
        Assert.Null(new FileInfo(link).LinkTarget);
        Assert.False(File.Exists(link) || Directory.Exists(link));
        Assert.Equal("keep", File.ReadAllText(kept));
    }

    [Fact]
    public async Task Delete_Directory_ReturnsError_AndLeavesItUnchanged()
    {
        string sub = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "keep.txt"), "keep");

        string result = await Delete(sub);

        Assert.StartsWith("error:", result);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(sub, "keep.txt")));
    }
}
