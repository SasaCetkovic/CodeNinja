using System.Text;
using System.Text.RegularExpressions;

namespace CodeNinja.Decisions;

/// <summary>The text shaping every decision point's state filter shares.</summary>
public static partial class DecisionText
{
    /// <summary>The text with every whitespace run collapsed to one space, trimmed; empty for null.</summary>
    public static string Collapse(string? text)
    {
        return WhitespaceRun().Replace(text ?? string.Empty, " ").Trim();
    }

    /// <summary>
    ///     The longest prefix of <paramref name="text" /> whose UTF-8 encoding fits in <paramref name="maxBytes" /> bytes,
    ///     cut only between Unicode scalar values, so a surrogate pair is never split. Empty when
    ///     <paramref name="maxBytes" /> is zero or less.
    /// </summary>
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

    /// <summary>Whether <paramref name="text" /> fits in <paramref name="maxBytes" /> UTF-8 bytes.</summary>
    public static bool FitsUtf8(string text, int maxBytes)
    {
        return Encoding.UTF8.GetByteCount(text) <= maxBytes;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRun();
}
