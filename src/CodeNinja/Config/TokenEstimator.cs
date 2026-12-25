using System.Text;

namespace CodeNinja.Config;

// Prefer provider usage when available. Character counts underestimate multibyte text such as CJK.
public static class TokenEstimator
{
    private const int _BytesPerToken = 4;

    public static int Estimate(string? text)
    {
        return string.IsNullOrEmpty(text) ? 0 : (int)FromUtf8ByteCount(Encoding.UTF8.GetByteCount(text));
    }

    public static long FromUtf8ByteCount(long byteCount)
    {
        // Round up so short non-empty text counts. Adding 3 before division could overflow long.MaxValue.
        return byteCount <= 0 ? 0 : byteCount / _BytesPerToken + (byteCount % _BytesPerToken == 0 ? 0 : 1);
    }
}