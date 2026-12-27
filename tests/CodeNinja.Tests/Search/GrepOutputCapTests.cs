using System.Text;
using CodeNinja.Search;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Search;

/// <summary>A9: <c>Grep</c> reads at most 1,000,000 characters of backend output, keeping whole records, then says so.</summary>
public sealed class GrepOutputCapTests : IDisposable
{
    private const int Cap = 1_000_000;

    private readonly string _root = Directory.CreateTempSubdirectory("cn-grep-cap-").FullName;

    public GrepOutputCapTests()
    {
        // 40,000 matching lines of 40 characters: about 1.9 million characters of content output.
        var text = new StringBuilder();
        for (var i = 0; i < 40_000; i++) text.Append("needle ").Append(i.ToString("D8")).Append(new string('x', 24)).Append('\n');
        File.WriteAllText(Path.Combine(_root, "big.txt"), text.ToString());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static void AssertCappedRecords(string result, Func<int, string> expected)
    {
        var lines = result.Split('\n');
        Assert.Equal("[output capped: further output discarded]", lines[^1]);
        var kept = lines.Length - 1;
        for (var i = 0; i < kept; i++) Assert.Equal(expected(i), lines[i]);

        // Each absolute path contributes to the cap. The displayed colon replaces rg's NUL one-for-one;
        // the next record, including its trailing LF, must not fit in the remaining space.
        var used = result.Length - lines[^1].Length;
        Assert.InRange(Cap - used, 0, expected(kept).Length);
    }

    private async Task<string> GrepAsync(AIFunctionArguments args) =>
        (string)(await new GrepTool(_root, false).Create().InvokeAsync(args))!;

    [Fact]
    public async Task ContentAndCountFloods_KeepWholeHitsFromTheFirstMillionCharacters_ThenTheMarker()
    {
        var content = await GrepAsync(new AIFunctionArguments { ["pattern"] = "needle", ["output_mode"] = "content" });
        var path = Path.Combine(_root, "big.txt");
        AssertCappedRecords(content, i => $"{path}:{i + 1}:needle {i:D8}{new string('x', 24)}");

        // 4,500 files with ~200-character names: over a million characters of path:N lines.
        var counts = Directory.CreateDirectory(Path.Combine(_root, "counts")).FullName;
        var padding = new string('x', 195);
        string CountPath(int file) => Path.Combine(counts, $"c{file:D5}{padding}.txt");
        for (var file = 0; file < 4500; file++)
            File.WriteAllText(CountPath(file), string.Concat(Enumerable.Repeat("needle\n", 10 + file % 9)));

        var count = await GrepAsync(new AIFunctionArguments { ["pattern"] = "needle", ["output_mode"] = "count", ["path"] = counts });
        AssertCappedRecords(count, i => $"{CountPath(i)}:{10 + i % 9}");
    }

    [Fact]
    public async Task Runner_WithACap_StopsTheBackend_AndIsNoError()
    {
        var argv = RipgrepRunner.BuildBaseArguments(false);
        argv.AddRange(["--no-heading", "-e", "needle", "--", _root]);

        var result = await RipgrepRunner.RunAsync(argv, _root, CancellationToken.None, maxOutputChars: 5000);

        Assert.True(result.OutputCapped);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(5000, result.StandardOutput.Length);
    }
}
