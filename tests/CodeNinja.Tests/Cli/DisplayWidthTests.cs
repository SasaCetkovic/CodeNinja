using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

public sealed class DisplayWidthTests
{
    [Theory]
    [InlineData("", 0)]
    [InlineData("abc ~", 5)]
    [InlineData("é", 1)]
    [InlineData("日本語", 6)]
    [InlineData("한글", 4)]
    [InlineData("ＡＢ", 4)] // fullwidth forms
    [InlineData("\U0001F600", 2)] // emoji, a surrogate pair
    [InlineData("⌚", 2)] // a BMP emoji with default emoji presentation
    [InlineData("\U00020000", 2)] // CJK extension B
    [InlineData("e\u0301x", 2)] // a combining acute accent
    [InlineData("a\u20DD", 1)] // an enclosing circle
    [InlineData("あ\u3099", 2)] // a nonspacing mark inside a wide range
    [InlineData("\u302A", 0)]
    [InlineData("a\u200Bb\u200Db", 3)] // zero-width space and joiner (format)
    [InlineData("a\u00ADb", 3)] // the soft hyphen takes a column
    [InlineData("\u0007\u001b\u007f\u0085", 0)] // controls
    [InlineData("\u2028\u2029", 0)] // line and paragraph separators
    [InlineData("\u1100\u1161\u11A8", 2)] // Hangul jamo: a wide lead, then a zero-width vowel and final
    [InlineData("\uD7B0\uD7FB", 0)]
    [InlineData("…", 1)] // the ellipsis of a cut (ambiguous width)
    [InlineData("¡─", 2)] // other ambiguous-width characters
    [InlineData("ｱ", 1)] // a halfwidth katakana
    [InlineData("\U0001F44D\U0001F3FD", 4)] // thumbs-up and a skin tone: the sum, though a joining terminal draws 2
    [InlineData("\U0001F1EF\U0001F1F5", 2)] // a regional-indicator flag
    [InlineData("\u2764\uFE0F", 1)] // a narrow symbol with emoji presentation: 1, though many terminals draw 2
    [InlineData("1\uFE0F\u20E3", 1)] // a keycap sequence
    public void WidthIsTheSumOfTheScalarWidths(string text, int columns) =>
        Assert.Equal(columns, DisplayWidth.Of(text));

    private delegate ReadOnlySpan<int> SpanGetter();

    [Fact]
    public void ALoneSurrogateTakesOneColumn()
    {
        Assert.Equal(1, DisplayWidth.Of("\uD83D"));
        Assert.Equal(1, DisplayWidth.Of("\uDE00"));
        Assert.Equal(3, DisplayWidth.Of("a\uDE00\uD83D"));
        Assert.Equal(1, DisplayWidth.Of(0xD83D));
    }

    [Fact]
    public void AZwjSequenceIsTheSumOfItsParts()
    {
        // man, ZWJ, woman, ZWJ, girl: three wide emoji and two zero-width joiners.
        const string family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        Assert.Equal(6, DisplayWidth.Of(family));
        // It is one cluster, so a cut keeps all of it or none.
        Assert.Equal(0, DisplayWidth.PrefixLength(family, 5));
        Assert.Equal(family.Length, DisplayWidth.PrefixLength(family, 6));
    }

    [Fact]
    public void TheWideTableIsSortedDisjointRangesOfTheExpectedSize()
    {
        // The table is a span over constant data; reflection reaches its getter through a span-returning delegate.
        var getter = typeof(DisplayWidth).GetProperty("Wide", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetMethod!;
        int[] wide = getter.CreateDelegate<SpanGetter>()().ToArray();
        Assert.Equal(0, wide.Length % 2);
        int covered = 0;
        for (int i = 0; i < wide.Length; i += 2)
        {
            Assert.True(wide[i] <= wide[i + 1], $"range {i / 2}");
            if (i > 0) Assert.True(wide[i] > wide[i - 1], $"range {i / 2}");
            covered += wide[i + 1] - wide[i] + 1;
        }
        Assert.Equal(182719, covered);
    }

    [Fact]
    public void TheWideTableHasItsFirstAndLastRanges()
    {
        Assert.Equal(1, DisplayWidth.Of(0x10FF));
        Assert.Equal(2, DisplayWidth.Of(0x1100));
        Assert.Equal(2, DisplayWidth.Of(0x115F));
        Assert.Equal(2, DisplayWidth.Of(0x30000));
        Assert.Equal(2, DisplayWidth.Of(0x3FFFD));
        Assert.Equal(1, DisplayWidth.Of(0x3FFFE));
        Assert.Equal(1, DisplayWidth.Of(0x303F));
        Assert.Equal(2, DisplayWidth.Of(0x3041));
    }

    [Theory]
    [InlineData("abcdef", 3, 3)]
    [InlineData("abcdef", 6, 6)]
    [InlineData("abcdef", 99, 6)]
    [InlineData("abcdef", 0, 0)]
    [InlineData("abcdef", -1, 0)]
    [InlineData("", 5, 0)]
    [InlineData("日本語", 0, 0)]
    [InlineData("日本語", 1, 0)]
    [InlineData("日本語", 2, 1)]
    [InlineData("日本語", 3, 1)] // the second character does not fit; a column stays empty
    [InlineData("日本語", 5, 2)]
    [InlineData("日本語", 6, 3)]
    [InlineData("a\U0001F600b", 2, 1)] // never half of a surrogate pair
    [InlineData("a\U0001F600b", 3, 3)]
    [InlineData("ae\u0301x", 1, 1)]
    [InlineData("ae\u0301x", 2, 3)] // a letter and its mark stay together
    [InlineData("e\u0301\u0302", 1, 3)]
    [InlineData("a日\u0301z", 2, 1)] // a wide cluster with a mark is dropped whole
    [InlineData("a日\u0301z", 3, 3)]
    [InlineData("a\r\nb", 1, 3)] // CRLF is one zero-width cluster
    [InlineData("\u1100\u1161\u11A8x", 1, 0)] // a Hangul syllable of three jamo is one cluster
    [InlineData("\u1100\u1161\u11A8x", 2, 3)]
    [InlineData("\U0001F1EF\U0001F1F5x", 1, 0)] // a flag is one cluster
    [InlineData("\U0001F1EF\U0001F1F5x", 2, 4)]
    public void PrefixKeepsWholeClustersWithinTheBudget(string text, int columns, int length)
    {
        Assert.Equal(length, DisplayWidth.PrefixLength(text, columns));
        Assert.True(DisplayWidth.Of(text.AsSpan(0, length)) <= Math.Max(0, columns));
    }

    [Fact]
    public void ClusterLengthIsOneTextElement()
    {
        Assert.Equal(0, DisplayWidth.ClusterLength(""));
        Assert.Equal(1, DisplayWidth.ClusterLength("ab"));
        Assert.Equal(2, DisplayWidth.ClusterLength("e\u0301x"));
        Assert.Equal(2, DisplayWidth.ClusterLength("\U0001F600x"));
        Assert.Equal(1, DisplayWidth.ClusterLength("\uD83Dx"));
    }

    [Fact]
    public void AsciiFastPathsAgreeWithTheScalarAndClusterRules()
    {
        string[] texts =
        [
            "", "plain ascii", "e\u0301e\u0301 accents", "abc\u0301", "a\u200Db", "1\uFE0F\u20E3 keycap",
            "wide 漢字 text", "tab\there", "mix 😀 é\u0302 end", "\uD800lone", "ascii then 漢", "\u0600a prepend",
            "x\r\ny", "  leading", "trailing  "
        ];

        foreach (var text in texts)
        {
            Assert.Equal(ReferenceWidth(text), DisplayWidth.Of(text));
            for (var columns = -1; columns <= ReferenceWidth(text) + 1; columns++)
                Assert.True(ReferencePrefix(text, columns) == DisplayWidth.PrefixLength(text, columns),
                    $"'{text}' at {columns} columns");
        }
    }

    // The rules without fast paths: a sum over scalars, and whole clusters while they fit.
    private static int ReferenceWidth(string text)
    {
        var columns = 0;
        for (var i = 0; i < text.Length;)
            if (System.Text.Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed) == System.Buffers.OperationStatus.Done)
            {
                columns += DisplayWidth.Of(rune.Value);
                i += consumed;
            }
            else
            {
                columns += DisplayWidth.Of(text[i]);
                i++;
            }

        return columns;
    }

    private static int ReferencePrefix(string text, int columns)
    {
        var length = 0;
        var used = 0;
        while (length < text.Length)
        {
            var cluster = Math.Max(1, System.Globalization.StringInfo.GetNextTextElementLength(text.AsSpan(length)));
            used += ReferenceWidth(text.Substring(length, cluster));

            if (used > columns) break;
            length += cluster;
        }

        return length;
    }
}
