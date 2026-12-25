using System.Text;
using System.Text.RegularExpressions;

namespace CodeNinja.Decisions;

public static partial class DecisionText
{
    public static string Collapse(string? text)
    {
        return WhitespaceRun().Replace(text ?? string.Empty, " ").Trim();
    }

    // Counting by rune avoids splitting a UTF-16 surrogate pair at the byte limit.
    public static ReadOnlySpan<char> CutUtf8(string text, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(text);
        var usedBytes = 0;
        var chars = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (usedBytes + rune.Utf8SequenceLength > maxBytes)
            {
                break;
            }

            usedBytes += rune.Utf8SequenceLength;
            chars += rune.Utf16SequenceLength;
        }

        return text.AsSpan(0, chars);
    }

    public static bool FitsUtf8(string text, int maxBytes)
    {
        return Encoding.UTF8.GetByteCount(text) <= maxBytes;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRun();
}
