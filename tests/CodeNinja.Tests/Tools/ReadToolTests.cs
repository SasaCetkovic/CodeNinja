using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class ReadToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cn-read-" + Guid.NewGuid().ToString("N"));

    public ReadToolTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static AIFunctionArguments Args(params (string Key, object? Value)[] pairs)
    {
        var args = new AIFunctionArguments();
        foreach (var (k, v) in pairs) args[k] = v;
        return args;
    }

    [Fact]
    public async Task Read_HappyPath_ReturnsCatNStyleLines()
    {
        string file = Path.Combine(_dir, "a.txt");
        File.WriteAllText(file, "first\nsecond\nthird\n");

        string result = await ReadTool.ExecuteAsync(Args(("file_path", file)), CancellationToken.None);

        Assert.Equal("     1\tfirst\n     2\tsecond\n     3\tthird\n", result);
    }

    [Fact]
    public async Task Read_OffsetAndLimit_ReturnsWindowWithOriginalLineNumbers()
    {
        string file = Path.Combine(_dir, "b.txt");
        File.WriteAllLines(file, Enumerable.Range(1, 10).Select(i => $"line{i}"));

        string result = await ReadTool.ExecuteAsync(Args(("file_path", file), ("offset", 4), ("limit", 2)), CancellationToken.None);

        Assert.Equal("     4\tline4\n     5\tline5\n(file continues: 5 more lines; use offset to read more)\n", result);
    }

    [Fact]
    public async Task Read_DefaultLimitIs2000Lines_AndLongLinesAreCut()
    {
        string file = Path.Combine(_dir, "c.txt");
        var lines = Enumerable.Range(1, 2100).Select(i => i == 1 ? new string('x', 2500) : "y").ToList();
        File.WriteAllLines(file, lines);

        string result = await ReadTool.ExecuteAsync(Args(("file_path", file)), CancellationToken.None);
        var outLines = result.TrimEnd('\n').Split('\n');

        Assert.Equal(2001, outLines.Length);
        Assert.Equal("     1\t" + new string('x', 2000), outLines[0]);
        Assert.StartsWith("  2000\t", outLines[^2]);
        Assert.Equal("(file continues: 100 more lines; use offset to read more)", outLines[^1]);
    }

    [Fact]
    public async Task Read_WindowReachesEndOfFile_NoContinuationLine()
    {
        string file = Path.Combine(_dir, "d.txt");
        File.WriteAllLines(file, Enumerable.Range(1, 5).Select(i => $"l{i}"));

        string result = await ReadTool.ExecuteAsync(Args(("file_path", file), ("offset", 4), ("limit", 2)), CancellationToken.None);

        Assert.Equal("     4\tl4\n     5\tl5\n", result);
    }

    [Fact]
    public async Task Read_RelativePath_ReturnsAbsolutePathError()
    {
        string result = await ReadTool.ExecuteAsync(Args(("file_path", "relative/file.txt")), CancellationToken.None);
        Assert.Equal("error: file_path must be an absolute path", result);
    }

    [Fact]
    public async Task Read_MissingFile_ReturnsNotFoundError()
    {
        string missing = Path.Combine(_dir, "nope.txt");
        string result = await ReadTool.ExecuteAsync(Args(("file_path", missing)), CancellationToken.None);
        Assert.Equal($"error: file not found: {missing}", result);
    }

    [Fact]
    public async Task Read_Directory_ReturnsDirectoryError()
    {
        string result = await ReadTool.ExecuteAsync(Args(("file_path", _dir)), CancellationToken.None);
        Assert.Equal($"error: {_dir} is a directory", result);
    }

    [Fact]
    public void ReadTool_Metadata_RequiresFilePathAndIsReadAccess()
    {
        var tool = ReadTool.Create();

        Assert.Equal("Read", tool.Name);
        Assert.Equal("read", tool.AdditionalProperties["cn.access"]);
        var required = tool.JsonSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["file_path"], required);
    }
}
