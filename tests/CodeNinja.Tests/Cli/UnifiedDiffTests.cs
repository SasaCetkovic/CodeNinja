using System.Text;
using System.Text.RegularExpressions;
using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

public sealed class UnifiedDiffTests
{
    private const string NoNewline = "\\ No newline at end of file";

    private static string Numbered(int count, Func<int, string>? line = null) =>
        string.Concat(Enumerable.Range(1, count).Select(i => (line?.Invoke(i) ?? i.ToString()) + "\n"));

    [Fact]
    public void OneChangedLineGetsThreeContextLinesOnEachSide()
    {
        string before = Numbered(10);
        string after = before.Replace("4\n", "four\n");

        Assert.Equal(["@@ -1,7 +1,7 @@", " 1", " 2", " 3", "-4", "+four", " 5", " 6", " 7"],
            UnifiedDiff.Lines(before, after));
    }

    [Fact]
    public void LastLineWithoutNewlineIsMarked()
    {
        Assert.Equal(
            ["@@ -1,2 +1,2 @@", " a", "-b", NoNewline, "+c", NoNewline],
            UnifiedDiff.Lines("a\nb", "a\nc"));
        // Adding the final newline changes the last line.
        Assert.Equal(["@@ -1 +1 @@", "-a", NoNewline, "+a"], UnifiedDiff.Lines("a", "a\n"));
        // An unchanged last line without a newline is marked once, as context.
        Assert.Equal(["@@ -1,2 +1,2 @@", "-a", "+b", " z", NoNewline], UnifiedDiff.Lines("a\nz", "b\nz"));
    }

    [Fact]
    public void NewFileAndFullDeleteAreOneHunkWithAZeroSide_AndOneLineRangesOmitTheCount()
    {
        Assert.Equal(["@@ -0,0 +1,3 @@", "+l1", "+l2", "+l3"], UnifiedDiff.Lines(null, "l1\nl2\nl3\n"));
        Assert.Equal(["@@ -1,2 +0,0 @@", "-a", "-b"], UnifiedDiff.Lines("a\nb\n", ""));
        Assert.Equal(["@@ -0,0 +1 @@", "+only"], UnifiedDiff.Lines(null, "only\n"));
        Assert.Equal(["@@ -1 +1 @@", "-a", "+b"], UnifiedDiff.Lines("a\n", "b\n"));
    }

    [Theory]
    [InlineData(1_800, false)] // One-sided middle, even within the edit budget.
    [InlineData(2_001, false)]
    [InlineData(2_002, true)] // Both sides nonempty, but the line-count difference alone exceeds the budget.
    public void LargeInsertionsAndDeletionsKeepContextWithoutBuildingAQuadraticTrace(int count, bool replace)
    {
        var shortText = replace ? "head\nold\ntail" : "head\ntail";
        var longText = "head\n" + Numbered(count) + "tail";
        var shortRange = replace ? "1,3" : "1,2";
        var longRange = $"1,{count + 2}";
        var numbers = Enumerable.Range(1, count);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var added = UnifiedDiff.Lines(shortText, longText);
        var deleted = UnifiedDiff.Lines(longText, shortText);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal([$"@@ -{shortRange} +{longRange} @@", " head", .. replace ? ["-old"] : Array.Empty<string>(),
            .. numbers.Select(i => $"+{i}"), " tail", NoNewline], added);
        Assert.Equal([$"@@ -{longRange} +{shortRange} @@", " head", .. numbers.Select(i => $"-{i}"),
            .. replace ? ["+old"] : Array.Empty<string>(), " tail", NoNewline], deleted);
        // A single 1,800-edit trace takes >12 MiB. Leave ample room for both inputs and rendered hunks.
        Assert.True(allocated < 4 * 1024 * 1024, $"Allocated {allocated:N0} bytes");
    }

    [Fact]
    public void ChangesAtMostSixLinesApartShareAHunk_FartherOnesSplit()
    {
        string before = Numbered(20);
        Assert.Equal(
            ["@@ -1,5 +1,5 @@", " 1", "-2", "+x2", " 3", " 4", " 5",
             "@@ -15,6 +15,6 @@", " 15", " 16", " 17", "-18", "+x18", " 19", " 20"],
            UnifiedDiff.Lines(before, Numbered(20, i => i is 2 or 18 ? "x" + i : i.ToString())));

        // Lines 4 and 11 have six unchanged lines between them, lines 4 and 12 seven.
        int Hunks(int second) => UnifiedDiff.Lines(before, Numbered(20, i => i == 4 || i == second ? "x" + i : i.ToString()))
            .Count(line => line.StartsWith("@@", StringComparison.Ordinal));
        Assert.Equal(1, Hunks(11));
        Assert.Equal(2, Hunks(12));
    }

    // DW-168: inputs over the line or character budget have no hunks; inputs exactly at it diff as before.
    [Fact]
    public void InputsOverTheLineOrCharacterBudgetGiveNoDiff_BeyondTheEditBoundTheMiddleIsReplacedAndStillApplies()
    {
        // 40,000 lines of both texts together, a last line without a newline counted too.
        string half = Numbered(20_000);
        Assert.NotEmpty(UnifiedDiff.Lines(half, Numbered(19_999) + "last"));
        Assert.Empty(UnifiedDiff.Lines(half, half + "last"));
        Assert.NotEmpty(UnifiedDiff.Lines(null, Numbered(40_000)));
        Assert.Empty(UnifiedDiff.Lines(null, Numbered(40_001)));

        // 2,097,152 characters of both texts together.
        string chars = new('a', 1_048_576);
        Assert.NotEmpty(UnifiedDiff.Lines(chars, chars[1..] + "b"));
        Assert.Empty(UnifiedDiff.Lines(chars, chars + "b"));
        Assert.NotEmpty(UnifiedDiff.Lines(null, new string('a', 2_097_152)));
        Assert.Empty(UnifiedDiff.Lines(null, new string('a', 2_097_153)));

        // 2,000 replaced lines need 4,000 deletions and additions, more than the search looks for.
        const int count = 2_000;
        string before = "same\n" + Numbered(count, i => "old" + i) + "tail\n";
        string after = "same\n" + Numbered(count, i => "new" + i) + "tail\n";
        var lines = UnifiedDiff.Lines(before, after);
        Assert.Equal($"@@ -1,{count + 2} +1,{count + 2} @@", lines[0]);
        Assert.Equal(" same", lines[1]);
        Assert.All(lines.Skip(2).Take(count), line => Assert.StartsWith("-old", line));
        Assert.All(lines.Skip(2 + count).Take(count), line => Assert.StartsWith("+new", line));
        Assert.Equal(" tail", lines[^1]);
        Assert.Equal(after, Apply(before, lines));
    }

    [Fact]
    public void RandomEditsApplyBackToTheNewText()
    {
        var random = new Random(1234);
        string[] alphabet = ["a", "b", "c", "d", "e"];
        for (int run = 0; run < 400; run++)
        {
            string before = RandomText(random, alphabet);
            string after = RandomText(random, alphabet);
            var lines = UnifiedDiff.Lines(before, after);
            Assert.Equal(after, Apply(before, lines));
            if (before == after) Assert.Empty(lines);
        }
    }

    [Fact]
    public void ShortestScriptKeepsTheLongestCommonLines()
    {
        // a b c a b b a → c b a b a c: the edit distance is 5 (Myers' paper example).
        var lines = UnifiedDiff.Lines("a\nb\nc\na\nb\nb\na\n", "c\nb\na\nb\na\nc\n");
        Assert.Equal(5, lines.Count(line => line[0] is '-' or '+'));
    }

    private static string RandomText(Random random, string[] alphabet)
    {
        int count = random.Next(0, 12);
        var text = new StringBuilder();
        for (int i = 0; i < count; i++) text.Append(alphabet[random.Next(alphabet.Length)]).Append('\n');
        if (count > 0 && random.Next(4) == 0) text.Length--; // sometimes no final newline
        return text.ToString();
    }

    /// <summary>
    /// Applies hunk lines to <paramref name="before"/>, checking every context and deleted line against it.
    /// </summary>
    private static string Apply(string before, IReadOnlyList<string> diff)
    {
        var old = Split(before);
        var result = new List<string>();
        int position = 0;
        var header = new Regex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@$");
        for (int i = 0; i < diff.Count;)
        {
            var match = header.Match(diff[i]);
            Assert.True(match.Success, diff[i]);
            int oldStart = int.Parse(match.Groups[1].Value);
            int oldCount = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 1;
            int newStart = int.Parse(match.Groups[3].Value);
            int newCount = match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : 1;
            int oldIndex = oldCount == 0 ? oldStart : oldStart - 1;
            Assert.True(oldIndex >= position);
            result.AddRange(old.Skip(position).Take(oldIndex - position));
            position = oldIndex;
            Assert.Equal(newCount == 0 ? newStart : newStart - 1, result.Count);
            int seenOld = 0, seenNew = 0;
            for (i++; i < diff.Count && !diff[i].StartsWith("@@", StringComparison.Ordinal); i++)
            {
                string line = diff[i];
                bool noNewline = i + 1 < diff.Count && diff[i + 1] == NoNewline;
                string text = line[1..] + (noNewline ? "" : "\n");
                switch (line[0])
                {
                    case ' ':
                        Assert.Equal(old[position], text);
                        result.Add(text);
                        position++; seenOld++; seenNew++;
                        break;
                    case '-':
                        Assert.Equal(old[position], text);
                        position++; seenOld++;
                        break;
                    case '+':
                        result.Add(text);
                        seenNew++;
                        break;
                    default:
                        Assert.Equal(NoNewline, line);
                        break;
                }
            }
            Assert.Equal(oldCount, seenOld);
            Assert.Equal(newCount, seenNew);
        }
        result.AddRange(old.Skip(position));
        return string.Concat(result);
    }

    private static List<string> Split(string text)
    {
        var lines = new List<string>();
        int start = 0;
        while (start < text.Length)
        {
            int newline = text.IndexOf('\n', start);
            if (newline < 0) { lines.Add(text[start..]); break; }
            lines.Add(text[start..(newline + 1)]);
            start = newline + 1;
        }
        return lines;
    }

    [Fact]
    public void ShownLinesKeepPlainTextAndReplaceEveryOtherSpecialCharacter()
    {
        // Every Control, Format and separator character but tab is a _; a CRLF break is not shown.
        Assert.Equal(["@@ -0,0 +1 @@", "+a_b_c\td_e_f"], UnifiedDiff.Lines(null, "a\u001bb\u202ec\td\u2028e\u0007f\n"));
        Assert.Equal(["@@ -1,2 +1,2 @@", " a", "-b", "+c"], UnifiedDiff.Lines("a\r\nb\r\n", "a\r\nc\r\n"));

        // Pure printable ASCII and tab (the fast path), then a mix: a lone CR, a line separator, a zero-width joiner
        // between emoji (a format character), a C1 control, a lone surrogate and an astral letter.
        var before = "plain\tascii ~!\r\nkeep\n";
        var after = "plain\tascii ~!\r\nmix\r\u2028\U0001F468\u200D\U0001F469\u0085\uD800x\U0001D400é\r\n";

        Assert.Equal(
            ["@@ -1,2 +1,2 @@", " plain\tascii ~!", "-keep", "+mix__\U0001F468_\U0001F469_\uD800x\U0001D400é"],
            UnifiedDiff.Lines(before, after));
    }
}
