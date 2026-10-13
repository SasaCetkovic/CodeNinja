using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class WriteToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cn-write-" + Guid.NewGuid().ToString("N"));

    public WriteToolTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static async Task<string> Write(string file, string content, CancellationToken cancellationToken = default) =>
        Assert.IsType<string>(await WriteTool.Create().InvokeAsync(
            new AIFunctionArguments { ["file_path"] = file, ["content"] = content }, cancellationToken));

    [Fact]
    public async Task Write_NewFileInMissingDirectory_CreatesParentsAndWritesUtf8WithoutBom()
    {
        string file = Path.Combine(_dir, "a", "b", "new.txt");

        string created = await Write(file, "héllo, a longer first text\n");

        Assert.False(created.StartsWith("error:", StringComparison.Ordinal), created);
        Assert.Equal("héllo, a longer first text\n"u8.ToArray(), File.ReadAllBytes(file));

        // Overwriting replaces the whole file, the longer old text included.
        string updated = await Write(file, "new");

        Assert.False(updated.StartsWith("error:", StringComparison.Ordinal), updated);
        Assert.Equal("new", File.ReadAllText(file));
    }

    [Fact]
    public async Task Write_CancelledWhileWriting_LeavesTheFileUnchangedOrWhole_NeverPartial()
    {
        // A cancel racing a large write, at several points: the call either stops before the write (the old text stays)
        // or the write completes; a cancellable write would leave a truncated file here.
        string file = Path.Combine(_dir, "large.txt");
        string content = new('x', 16 * 1024 * 1024);
        foreach (int delayMs in new[] { 0, 1, 2, 5, 10 })
        {
            File.WriteAllText(file, "old");
            using var cts = new CancellationTokenSource();
            Task<string> write = Task.Run(() => Write(file, content, cts.Token));
            cts.CancelAfter(delayMs);
            try
            {
                await write;
            }
            catch (OperationCanceledException)
            {
            }

            long length = new FileInfo(file).Length;
            Assert.True(length == 3 || length == content.Length, $"partial file after a cancel at {delayMs} ms: {length} bytes");
        }
    }
}
