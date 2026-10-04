using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>CodeNinja's shared token estimate: one token per four UTF-8 bytes, rounded up (FR25, AD-12).</summary>
public sealed class TokenEstimatorTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("a", 1)]
    [InlineData("abcd", 1)]
    [InlineData("abcde", 2)]
    [InlineData("é", 1)] // 2 bytes
    [InlineData("目录", 2)] // 3 bytes each: 6 bytes, so 2 tokens rather than the 1 that chars would give
    [InlineData("😀", 1)] // 4 bytes, 2 UTF-16 chars
    public void EstimateCountsUtf8BytesFourToATokenRoundedUp(string? text, int expected)
    {
        Assert.Equal(expected, TokenEstimator.Estimate(text));
    }

    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(-1L, 0L)]
    [InlineData(long.MinValue, 0L)]
    [InlineData(1L, 1L)]
    [InlineData(4L, 1L)]
    [InlineData(5L, 2L)]
    [InlineData(long.MaxValue, long.MaxValue / 4 + 1)]
    [InlineData(long.MaxValue - 3, long.MaxValue / 4)]
    public void FromUtf8ByteCountRoundsUpWithoutOverflow(long byteCount, long expected)
    {
        Assert.Equal(expected, TokenEstimator.FromUtf8ByteCount(byteCount));
    }

    [Fact]
    public void BytesPerTokenIsFour()
    {
        Assert.Equal(4, TokenEstimator.BytesPerToken);
    }
}
