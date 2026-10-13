using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class ReadToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cn-read-" + Guid.NewGuid().ToString("N"));

    public ReadToolTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static async Task<string> Read(params (string Key, object? Value)[] pairs)
    {
        var args = new AIFunctionArguments();
        foreach (var (k, v) in pairs) args[k] = v;
        return Assert.IsType<string>(await ReadTool.Create().InvokeAsync(args, CancellationToken.None));
    }

    [Fact]
    public async Task Read_OffsetAndLimit_ReturnsWindowWithOriginalLineNumbers()
    {
        string file = Path.Combine(_dir, "b.txt");
        File.WriteAllLines(file, Enumerable.Range(1, 10).Select(i => $"line{i}"));

        var outLines = (await Read(("file_path", file), ("offset", 4), ("limit", 2))).TrimEnd('\n').Split('\n');

        Assert.Equal(["     4\tline4", "     5\tline5"], outLines[..2]);
        Assert.Contains("5 more lines", Assert.Single(outLines[2..]));
    }

    [Fact]
    public async Task Read_DefaultLimitIs2000Lines_AndLongLinesAreCut()
    {
        string file = Path.Combine(_dir, "c.txt");
        var lines = Enumerable.Range(1, 2100).Select(i => i == 1 ? new string('x', 2500) : "y").ToList();
        File.WriteAllLines(file, lines);

        var outLines = (await Read(("file_path", file))).TrimEnd('\n').Split('\n');

        Assert.Equal(2001, outLines.Length);
        Assert.Equal("     1\t" + new string('x', 2000), outLines[0]);
        Assert.StartsWith("  2000\t", outLines[^2]);
        Assert.Contains("100 more lines", outLines[^1]);
    }
}
