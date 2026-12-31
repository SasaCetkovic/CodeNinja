using System.Text;
using CodeNinja.Config;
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

        // The same whole records must fit when one shared cap spans many listed-file batches.
        var listed = await GrepAsync(new AIFunctionArguments
        {
            ["pattern"] = "needle", ["output_mode"] = "count", ["path"] = counts,
            ["glob"] = "*.txt", ["respectIgnore"] = true
        });
        Assert.Equal(count, listed);
    }

    private static void FillOutput(string first, int size)
    {
        var rows = size / (first.Length + 200);
        var text = new StringBuilder();
        for (var line = 1; line <= rows; line++)
        {
            var width = size / rows + (line <= size % rows ? 1 : 0);
            text.Append("needle".PadRight(width - $"{first}:{line}:\n".Length, 'x')).Append('\n');
        }
        File.WriteAllText(first, text.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ListedBatches_KeepTheLastWholeRecordAndChargeContextSeparators(int context)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "boundary")).FullName;
        var first = Path.Combine(folder, "000.txt");
        var last = Path.Combine(folder, "500.txt");
        for (var i = 1; i <= 500; i++) File.WriteAllText(Path.Combine(folder, $"{i:D3}.txt"), "");

        // Fill the cap exactly, or leave room for the later batch's hit but not its preceding "--\n".
        var size = Cap - (context == 0 ? 0 : $"{last}:1:needle\n".Length);
        FillOutput(first, size);

        var args = new AIFunctionArguments
        {
            ["pattern"] = "needle", ["output_mode"] = "content", ["path"] = folder, ["-C"] = context, ["respectIgnore"] = false
        };
        var direct = await GrepAsync(args);
        args["respectIgnore"] = true;
        Assert.Equal(size - 1, direct.Length); // The final LF is counted but not displayed.
        args["glob"] = "*.txt";
        Assert.Equal(direct, await GrepAsync(args)); // No later hits, so no cap marker.

        File.WriteAllText(last, "needle\n");
        Assert.Equal(direct + "\n" + GrepTool.CappedMarker, await GrepAsync(args));
    }

    [Fact]
    public async Task ListedBatches_DoNotChargeOrDisplayASeparatorBeforeABinaryNotice()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "binary")).FullName;
        var first = Path.Combine(folder, "000.txt");
        var binary = Path.Combine(folder, "500.txt");
        var last = Path.Combine(folder, "501.txt");
        for (var i = 1; i < 500; i++) File.WriteAllText(Path.Combine(folder, $"{i:D3}.txt"), "");
        File.WriteAllText(binary, "needle\0\n");
        var args = new AIFunctionArguments
        {
            ["pattern"] = "needle", ["output_mode"] = "content", ["path"] = binary, ["-C"] = 1, ["respectIgnore"] = true
        };
        var notice = await GrepAsync(args);
        Assert.StartsWith(binary + ": binary file matches", notice);

        // The notice and its LF fit exactly. Reserving a separator would drop the notice.
        FillOutput(first, Cap - notice.Length - 1);
        args["path"] = folder;
        args["glob"] = "*.txt";
        var full = await GrepAsync(args);
        Assert.Equal(Cap - 1, full.Length);
        Assert.EndsWith("\n" + notice, full);

        File.WriteAllText(first, "needle\n");
        File.WriteAllText(last, "needle\n");
        var pair = $"{first}:1:needle\n{notice}";
        var expected = $"{pair}\n--\n{last}:1:needle";
        Assert.Equal(expected, await GrepAsync(args));
        args["head_limit"] = 2;
        Assert.Equal(pair, await GrepAsync(args));

        // The text group immediately before the notice is hidden, including its separator.
        args.Remove("head_limit");
        File.WriteAllText(Path.Combine(folder, "001.txt"), "needle\n");
        var sensitive = new SensitiveFiles(_root, ["001.txt"]);
        var filtered = await new GrepTool(_root, false, sensitive).Create().InvokeAsync(args);
        Assert.Equal(SensitiveFiles.WithheldNotice(1) + "\n" + expected, filtered);
    }

    [Session.PlatformFact(Session.Needs.Unix)] // Windows doesn't permit LF in filenames.
    public async Task ListedBatches_SeparateTextGroupsEvenWhenTheNextPathContainsALineBreak()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "groups")).FullName;
        for (var i = 0; i < 500; i++) File.WriteAllText(Path.Combine(folder, $"{i:D3}.txt"), i == 0 ? "needle\n" : "");
        File.WriteAllText(Path.Combine(folder, "500\n.txt"), "needle\n");
        var args = new AIFunctionArguments
        {
            ["pattern"] = "needle", ["output_mode"] = "content", ["path"] = folder, ["-C"] = 1, ["respectIgnore"] = false
        };
        var direct = await GrepAsync(args);
        args["respectIgnore"] = true;
        Assert.Contains("\n--\n", direct);
        args["glob"] = "*.txt";
        Assert.Equal(direct, await GrepAsync(args));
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
