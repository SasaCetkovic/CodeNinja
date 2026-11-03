using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class ReadToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cn-read-" + Guid.NewGuid().ToString("N"));

    public ReadToolTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static Task<string> Read(params (string Key, object? Value)[] pairs) => Read(ReadTool.Create(), pairs);

    private static async Task<string> Read(ToolFunction tool, params (string Key, object? Value)[] pairs)
    {
        var args = new AIFunctionArguments();
        foreach (var (k, v) in pairs) args[k] = v;
        return Assert.IsType<string>(await tool.InvokeAsync(args, CancellationToken.None));
    }

    private static string Marker(int omitted) => $" [... {omitted} more characters on this line; Read with full: true for whole lines]";

    private string WriteFile(string name, IEnumerable<string> lines)
    {
        string file = Path.Combine(_dir, name);
        File.WriteAllLines(file, lines);
        return file;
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
        Assert.Equal("     1\t" + new string('x', 2000) + Marker(500), outLines[0]);
        Assert.StartsWith("  2000\t", outLines[^2]);
        Assert.Contains("100 more lines", outLines[^1]);
    }

    [Fact]
    public async Task Read_LongLine_KeepsFirst2000Characters_AndMarksTheRest()
    {
        string file = WriteFile("long.txt", [new string('x', 2000) + new string('y', 13000)]);

        Assert.Equal("     1\t" + new string('x', 2000) + Marker(13000) + "\n", await Read(("file_path", file)));
    }

    [Fact]
    public async Task Read_LongLineWithFull_ReturnsItWhole()
    {
        string line = string.Concat(Enumerable.Range(0, 1500).Select(i => $"word{i:D5} "));
        string file = WriteFile("long.txt", [line]);

        Assert.Equal(15000, line.Length);
        Assert.Equal("     1\t" + line + "\n", await Read(("file_path", file), ("full", true)));
    }

    [Fact]
    public async Task Read_SurrogatePairAtTheCut_IsKeptOutWhole()
    {
        // Units 2000 and 2001 (1-based) are one emoji, so the cut moves back a unit and the pair counts as left out.
        string line = new string('a', 1999) + "\U0001F600" + new string('b', 99);
        string file = WriteFile("emoji.txt", [line]);

        Assert.Equal("     1\t" + new string('a', 1999) + Marker(101) + "\n", await Read(("file_path", file)));
    }

    [Fact]
    public async Task Read_LineOfExactly2000Characters_IsNotMarked()
    {
        string line = new string('x', 2000);
        string file = WriteFile("exact.txt", [line]);

        Assert.Equal("     1\t" + line + "\n", await Read(("file_path", file)));
    }

    [Fact]
    public async Task Read_FullWithAWindow_ReturnsThoseLinesWhole_AndCountsTheRest()
    {
        var lines = Enumerable.Range(1, 6).Select(i => new string((char)('a' + i), 3000)).ToList();
        string file = WriteFile("window.txt", lines);

        var outLines = (await Read(("file_path", file), ("offset", 3), ("limit", 2), ("full", true))).TrimEnd('\n').Split('\n');

        Assert.Equal(["     3\t" + lines[2], "     4\t" + lines[3], "(file continues: 2 more lines; use offset to read more)"], outLines);
    }

    [Fact]
    public async Task Read_FullOnAnOrdinaryLargeFile_ReturnsEveryLine()
    {
        var lines = Enumerable.Range(1, 400).Select(i => $"line {i:D4} ".PadRight(40, '.')).ToList();
        string file = WriteFile("large.txt", lines);

        var result = await Read(("file_path", file), ("full", true));

        Assert.Equal(16000, lines.Sum(line => line.Length));
        Assert.Equal(lines.Select((line, i) => $"{i + 1,6}\t{line}"), result.TrimEnd('\n').Split('\n'));
    }

    private static string SomeFit(int max, int offset, int fit) =>
        $"error: with full: true the result would be longer than {max} characters, the limit set by tools.read.maxFullChars; " +
        $"the first {fit} lines from line {offset} fit (offset {offset}, limit {fit}); read the rest from later offsets, or find the text you need with Grep";

    [Fact]
    public async Task Read_FullOverTheLimit_SaysHowManyLinesFit_WithoutFileText()
    {
        // 1,500 lines of 100 characters: 150,000 characters, over the 100,000 default. 925 numbered lines of 108
        // characters (99,900) and the 58-character footer fit; a 926th line would not.
        var lines = Enumerable.Range(1, 1500).Select(i => $"secret{i:D4}".PadRight(100, '-')).ToList();
        string file = WriteFile("big.txt", lines);

        var result = await Read(("file_path", file), ("full", true));

        Assert.Equal(SomeFit(100000, 1, 925), result);
        Assert.DoesNotContain("secret", result);

        // The advice works: that window is returned whole, ending with the footer.
        var window = (await Read(("file_path", file), ("offset", 1), ("limit", 925), ("full", true))).TrimEnd('\n').Split('\n');
        Assert.Equal(926, window.Length);
        Assert.Equal("(file continues: 575 more lines; use offset to read more)", window[^1]);
    }

    [Fact]
    public async Task Read_FullWhereOnlyTheFooterPassesTheLimit_CountsTheLinesThatFitWithTheirFooter()
    {
        // Each numbered line is 9 characters and a one-digit footer 56: four lines and the footer come to 92, two lines
        // and theirs to 74.
        var tool = ReadTool.Create(maxFullChars: 80);
        string file = WriteFile("small.txt", ["a", "b", "c", "d", "e"]);

        Assert.Equal(SomeFit(80, 1, 2), await Read(tool, ("file_path", file), ("limit", 4), ("full", true)));
        Assert.Equal("     1\ta\n     2\tb\n(file continues: 3 more lines; use offset to read more)\n",
            await Read(tool, ("file_path", file), ("limit", 2), ("full", true)));
        Assert.Equal("     1\ta\n     2\tb\n     3\tc\n     4\td\n     5\te\n", await Read(tool, ("file_path", file), ("full", true)));
    }

    [Fact]
    public async Task Read_FullOnASingleLineOverTheLimit_SuggestsGrep()
    {
        var tool = ReadTool.Create(maxFullChars: 10000);
        string file = WriteFile("one-long.txt", ["short", new string('x', 15000), "after"]);

        Assert.Equal(
            "error: with full: true line 2 alone would come to more than 10000 characters, the limit set by tools.read.maxFullChars; " +
            "find the text you need in it with Grep",
            await Read(tool, ("file_path", file), ("offset", 2), ("full", true)));
        Assert.Equal(SomeFit(10000, 1, 1), await Read(tool, ("file_path", file), ("full", true)));
    }

    [Fact]
    public async Task Read_FullWithATinyLimit_StillReturnsTheNotices()
    {
        var tool = ReadTool.Create(maxFullChars: 5);
        string empty = WriteFile("empty.txt", []);
        string small = WriteFile("small.txt", ["one", "two", "three"]);

        Assert.Equal("(file is empty)", await Read(tool, ("file_path", empty), ("full", true)));
        Assert.Equal("(no lines at offset 10; the file has 3 lines)", await Read(tool, ("file_path", small), ("offset", 10), ("full", true)));
    }

    [Fact]
    public async Task Read_FullWithTheLimitRaised_ReturnsTheWholeFile()
    {
        var lines = Enumerable.Range(1, 1500).Select(i => $"line{i:D4}".PadRight(100, '-')).ToList();
        string file = WriteFile("big.txt", lines);

        var result = await Read(ReadTool.Create(maxFullChars: 200_000), ("file_path", file), ("full", true));

        Assert.Equal(150_000, lines.Sum(line => line.Length));
        Assert.Equal(lines.Select((line, i) => $"{i + 1,6}\t{line}"), result.TrimEnd('\n').Split('\n'));
    }

    [Fact]
    public async Task Read_FullOnAMissingFile_FailsAsWithout()
    {
        string missing = Path.Combine(_dir, "missing.txt");

        var plain = await Read(("file_path", missing));

        Assert.StartsWith("error:", plain);
        Assert.Equal(plain, await Read(("file_path", missing), ("full", true)));
    }
}
