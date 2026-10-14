using System.Text;

namespace CodeNinja.Config;

/// <summary>
///     CodeNinja's model-independent token estimate (FR25, AD-12): one token per four UTF-8 bytes, rounded up. It is not a
///     provider tokenizer, so every count it gives is an estimate, and provider-reported usage wins wherever it exists.
///     Counting UTF-8 bytes rather than chars keeps multibyte text (CJK is three bytes a char) from being under-counted, and
///     rounding up keeps short non-empty text above zero. It is the shared token estimate: the repository map budget
///     (<c>codeIntel.repoMapTokens</c>) and <c>/context</c> (Story 11.3) use it. Jev's hard request limit
///     (<c>JevLimits.MaxStateAndQuestionBytes</c>) counts bytes instead, as a deliberately stricter bound.
/// </summary>
public static class TokenEstimator
{
    /// <summary>UTF-8 bytes per estimated token.</summary>
    private const int _BytesPerToken = 4;

    /// <summary>The estimated tokens of <paramref name="text" />: 0 for null or empty text, otherwise its UTF-8 byte count divided by four, rounded up.</summary>
    public static int Estimate(string? text)
    {
        return string.IsNullOrEmpty(text) ? 0 : (int)FromUtf8ByteCount(Encoding.UTF8.GetByteCount(text));
    }

    /// <summary>The estimated tokens of <paramref name="byteCount" /> UTF-8 bytes: 0 for a count of 0 or less, otherwise the count divided by four, rounded up.</summary>
    public static long FromUtf8ByteCount(long byteCount)
    {
        // Quotient plus a remainder carry, so long.MaxValue cannot overflow the way (byteCount + 3) / 4 would.
        return byteCount <= 0 ? 0 : byteCount / _BytesPerToken + (byteCount % _BytesPerToken == 0 ? 0 : 1);
    }
}