using System.Text;
using System.Text.RegularExpressions;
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

    /// <summary>The kept records of a capped result, after checking it ends with one capped line and stays within the cap.</summary>
    private static string[] CappedRecords(string result)
    {
        var marker = result[(result.LastIndexOf('\n') + 1)..];
        Assert.Contains("capped", marker);
        Assert.True(result.Length <= Cap + marker.Length + 1, $"length {result.Length}");
        return result[..^(marker.Length + 1)].Split('\n');
    }

    private async Task<string> GrepAsync(AIFunctionArguments args) =>
        (string)(await new GrepTool(_root, false).Create().InvokeAsync(args))!;

    [Fact]
    public async Task ContentAndCountFloods_KeepWholeHitsFromTheFirstMillionCharacters_ThenTheMarker()
    {
        var lines = CappedRecords(await GrepAsync(new AIFunctionArguments { ["pattern"] = "needle", ["output_mode"] = "content" }));

        Assert.True(lines.Length > 10_000, $"{lines.Length} lines");
        var path = Path.Combine(_root, "big.txt");
        Assert.All(lines, line => Assert.Matches("^" + Regex.Escape(path) + @":\d+:needle \d{8}x{24}$", line));
        Assert.Equal(path + ":1:needle 00000000" + new string('x', 24), lines[0]);

        // 4,500 files with ~200-character names: over a million characters of path:N lines.
        var counts = Directory.CreateDirectory(Path.Combine(_root, "counts")).FullName;
        var padding = new string('x', 195);
        for (var file = 0; file < 4500; file++)
            File.WriteAllText(Path.Combine(counts, $"c{file:D5}{padding}.txt"), string.Concat(Enumerable.Repeat("needle\n", 10 + file % 9)));

        var countLines = CappedRecords(await GrepAsync(
            new AIFunctionArguments { ["pattern"] = "needle", ["output_mode"] = "count", ["path"] = counts }));

        Assert.True(countLines.Length > 3000, $"{countLines.Length} lines");
        Assert.All(countLines, line =>
        {
            var match = Regex.Match(line, "^" + Regex.Escape(counts) + "/c(\\d{5})" + padding + @"\.txt:(\d+)$");
            Assert.True(match.Success, line);
            Assert.Equal(10 + int.Parse(match.Groups[1].Value) % 9, int.Parse(match.Groups[2].Value));
        });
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
