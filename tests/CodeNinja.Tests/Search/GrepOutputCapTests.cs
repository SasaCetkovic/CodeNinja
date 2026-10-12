using System.Text;
using System.Text.RegularExpressions;
using CodeNinja.Search;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Search;

/// <summary>A9: <c>Grep</c> reads at most 1,000,000 characters of backend output; other searches read it whole.</summary>
public sealed class GrepOutputCapTests : IDisposable
{
    private const string Marker = "[output capped: further output discarded]";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-grep-cap-").FullName;

    public GrepOutputCapTests()
    {
        // 40,000 matching lines of 40 characters: about 1.9 million characters of content output.
        var text = new StringBuilder();
        for (var i = 0; i < 40_000; i++) text.Append("needle ").Append(i.ToString("D8")).Append(new string('x', 24)).Append('\n');
        File.WriteAllText(Path.Combine(_root, "big.txt"), text.ToString());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ContentFlood_KeepsWholeHitsFromTheFirstMillionCharacters_ThenTheMarker()
    {
        var args = new AIFunctionArguments { ["pattern"] = "needle", ["output_mode"] = "content" };

        var result = await new GrepTool(_root, false).ExecuteAsync(args, CancellationToken.None);

        Assert.EndsWith("\n" + Marker, result, StringComparison.Ordinal);
        var lines = result[..^(Marker.Length + 1)].Split('\n');
        Assert.True(result.Length <= 1_000_000 + Marker.Length + 1, $"length {result.Length}");
        Assert.True(lines.Length > 10_000, $"{lines.Length} lines");
        var path = Path.Combine(_root, "big.txt");
        Assert.All(lines, line => Assert.Matches("^" + Regex.Escape(path) + @":\d+:needle \d{8}x{24}$", line));
        Assert.Equal(path + ":1:needle 00000000" + new string('x', 24), lines[0]);
    }

    [Fact]
    public async Task ListedFileBatchesFlood_StopAtTheCapAcrossBatches_KeepingWholeHits()
    {
        // 1,000 files (two batches of listed files with respectIgnore and a glob) of 15 hits each: about 750,000
        // characters per batch, so the cap is reached in the second batch.
        var many = Directory.CreateDirectory(Path.Combine(_root, "many")).FullName;
        for (var file = 0; file < 1000; file++)
        {
            var text = new StringBuilder();
            for (var line = 0; line < 15; line++)
                text.Append("needle ").Append(file.ToString("D4")).Append('-').Append(line.ToString("D2")).Append(new string('x', 40)).Append('\n');
            File.WriteAllText(Path.Combine(many, $"f{file:D4}.log"), text.ToString());
        }

        var args = new AIFunctionArguments
        {
            ["pattern"] = "needle", ["output_mode"] = "content", ["glob"] = "*.log", ["respectIgnore"] = true, ["path"] = many
        };

        var result = await new GrepTool(_root, false).ExecuteAsync(args, CancellationToken.None);

        Assert.EndsWith("\n" + Marker, result, StringComparison.Ordinal);
        Assert.True(result.Length <= 1_000_000 + Marker.Length + 1, $"length {result.Length}");
        var lines = result[..^(Marker.Length + 1)].Split('\n');
        Assert.True(lines.Length > 500 * 15, $"{lines.Length} lines: the second batch added none");
        Assert.All(lines, line => Assert.Matches("^" + Regex.Escape(many) + @"/f(\d{4})\.log:(\d+):needle \1-\d{2}x{40}$", line));
        Assert.Equal(Path.Combine(many, "f0000.log") + ":1:needle 0000-00" + new string('x', 40), lines[0]);
    }

    [Fact]
    public async Task CountFlood_KeepsOnlyWholeCountLines_WithTheirTrueCounts()
    {
        // 4,500 files with ~200-character names: over a million characters of path:N lines.
        var counts = Directory.CreateDirectory(Path.Combine(_root, "counts")).FullName;
        var padding = new string('x', 195);
        for (var file = 0; file < 4500; file++)
            File.WriteAllText(Path.Combine(counts, $"c{file:D5}{padding}.txt"), string.Concat(Enumerable.Repeat("needle\n", 10 + file % 9)));

        var args = new AIFunctionArguments { ["pattern"] = "needle", ["output_mode"] = "count", ["path"] = counts };

        var result = await new GrepTool(_root, false).ExecuteAsync(args, CancellationToken.None);

        Assert.EndsWith("\n" + Marker, result, StringComparison.Ordinal);
        Assert.True(result.Length <= 1_000_000 + Marker.Length + 1, $"length {result.Length}");
        var lines = result[..^(Marker.Length + 1)].Split('\n');
        Assert.True(lines.Length > 3000, $"{lines.Length} lines");
        Assert.All(lines, line =>
        {
            var match = Regex.Match(line, "^" + Regex.Escape(counts) + "/c(\\d{5})" + padding + @"\.txt:(\d+)$");
            Assert.True(match.Success, line);
            Assert.Equal(10 + int.Parse(match.Groups[1].Value) % 9, int.Parse(match.Groups[2].Value));
        });
    }

    [Fact]
    public async Task SmallOutput_HasNoMarker()
    {
        var args = new AIFunctionArguments { ["pattern"] = "needle 00000001", ["output_mode"] = "content" };

        var result = await new GrepTool(_root, false).ExecuteAsync(args, CancellationToken.None);

        Assert.Equal(Path.Combine(_root, "big.txt") + ":2:needle 00000001" + new string('x', 24), result);
    }

    [Fact]
    public async Task Runner_WithoutACap_ReadsTheWholeOutput()
    {
        var argv = RipgrepRunner.BuildBaseArguments(false);
        argv.AddRange(["--no-heading", "-e", "needle", "--", _root]);

        var result = await RipgrepRunner.RunAsync(argv, _root, CancellationToken.None);

        Assert.False(result.OutputCapped);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(40_000, result.StandardOutput.Count(c => c == '\n'));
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
