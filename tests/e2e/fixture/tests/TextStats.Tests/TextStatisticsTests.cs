using TextStats;

namespace TextStats.Tests;

public class TextStatisticsTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("   ", 0)]
    [InlineData("hello", 1)]
    [InlineData("hello world", 2)]
    [InlineData("  several   spaces\tand\nlines ", 4)]
    public void WordCount_CountsWhitespaceSeparatedWords(string? text, int expected)
    {
        Assert.Equal(expected, TextStatistics.WordCount(text));
    }

    [Fact]
    public void CharacterCount_IncludesWhitespaceByDefault()
    {
        Assert.Equal(11, TextStatistics.CharacterCount("hello world"));
    }

    [Fact]
    public void CharacterCount_CanExcludeWhitespace()
    {
        Assert.Equal(10, TextStatistics.CharacterCount("hello world", includeWhitespace: false));
    }

    [Fact]
    public void CharacterCount_NullIsZero()
    {
        Assert.Equal(0, TextStatistics.CharacterCount(null));
    }
}
