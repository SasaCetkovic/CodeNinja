using CodeNinja.Jev;

namespace CodeNinja.Tests.Jev;

/// <summary>The shared Jev text shaping (B7).</summary>
public sealed class JevTextTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("  a \t\n b\r\n\r\nc  ", "a b c")]
    [InlineData("one", "one")]
    public void Collapse_CollapsesWhitespaceRuns_AndTrims(string? text, string expected)
    {
        Assert.Equal(expected, JevText.Collapse(text));
    }

    [Theory]
    [InlineData("abcdef", 3, "abc")]
    [InlineData("abc", 10, "abc")]
    [InlineData("abc", 0, "")]
    [InlineData("abc", -5, "")]
    [InlineData("ačb", 2, "a")]
    [InlineData("ačb", 3, "ač")]
    [InlineData("a😀b", 4, "a")]
    [InlineData("a😀b", 5, "a😀")]
    public void CutUtf8_KeepsTheLongestPrefixThatFits_WithoutSplittingAScalar(string text, int maxBytes, string expected)
    {
        Assert.Equal(expected, JevText.CutUtf8(text, maxBytes).ToString());
    }

    [Fact]
    public void FitsUtf8_CountsUtf8Bytes()
    {
        Assert.True(JevText.FitsUtf8("čč", 4));
        Assert.False(JevText.FitsUtf8("čč", 3));
    }
}
