using System.Buffers;
using System.Globalization;
using System.Text;

namespace CodeNinja.Cli;

/// <summary>
///     The one rule for how many terminal columns text takes, used wherever text is measured or cut against the terminal
///     width (the <see cref="LineEditor" /> row and suggestion rows, and <see cref="ToolActivityRenderer.Fit" />).
/// </summary>
/// <remarks>
///     The width of a string is the sum of the widths of its Unicode scalar values (wcwidth-style). A scalar takes 0
///     columns when it is a nonspacing or enclosing mark, a control or format character (the soft hyphen U+00AD takes 1),
///     a line or paragraph separator, or a Hangul medial or final jamo (U+1160–U+11FF, U+D7B0–U+D7FF); 2 columns when it
///     is East Asian Wide or Fullwidth (Unicode 16 <c>EastAsianWidth.txt</c>, which covers emoji with default emoji
///     presentation); and 1 column otherwise, including a lone surrogate. Terminals disagree on emoji sequences: the sum
///     over-counts ZWJ and skin-tone sequences on terminals that join them, and under-counts U+FE0F emoji presentation
///     sequences and keycap sequences by one column on terminals that draw them wide. Text that went through
///     <c>DisplayText.Safe</c> has no control or format characters left, so those zero-width rules matter for the editor's
///     input and prompt. A cut keeps whole grapheme clusters (<see cref="StringInfo" /> text elements).
/// </remarks>
public static class DisplayWidth
{
    // Every W and F range of Unicode 16 EastAsianWidth.txt, adjacent ranges merged: first, last, first, last, …
    // A span over constant data: no array is allocated.
    private static ReadOnlySpan<int> Wide =>
    [
        0x1100, 0x115F, 0x231A, 0x231B, 0x2329, 0x232A, 0x23E9, 0x23EC,
        0x23F0, 0x23F0, 0x23F3, 0x23F3, 0x25FD, 0x25FE, 0x2614, 0x2615,
        0x2630, 0x2637, 0x2648, 0x2653, 0x267F, 0x267F, 0x268A, 0x268F,
        0x2693, 0x2693, 0x26A1, 0x26A1, 0x26AA, 0x26AB, 0x26BD, 0x26BE,
        0x26C4, 0x26C5, 0x26CE, 0x26CE, 0x26D4, 0x26D4, 0x26EA, 0x26EA,
        0x26F2, 0x26F3, 0x26F5, 0x26F5, 0x26FA, 0x26FA, 0x26FD, 0x26FD,
        0x2705, 0x2705, 0x270A, 0x270B, 0x2728, 0x2728, 0x274C, 0x274C,
        0x274E, 0x274E, 0x2753, 0x2755, 0x2757, 0x2757, 0x2795, 0x2797,
        0x27B0, 0x27B0, 0x27BF, 0x27BF, 0x2B1B, 0x2B1C, 0x2B50, 0x2B50,
        0x2B55, 0x2B55, 0x2E80, 0x2E99, 0x2E9B, 0x2EF3, 0x2F00, 0x2FD5,
        0x2FF0, 0x303E, 0x3041, 0x3096, 0x3099, 0x30FF, 0x3105, 0x312F,
        0x3131, 0x318E, 0x3190, 0x31E5, 0x31EF, 0x321E, 0x3220, 0x3247,
        0x3250, 0xA48C, 0xA490, 0xA4C6, 0xA960, 0xA97C, 0xAC00, 0xD7A3,
        0xF900, 0xFAFF, 0xFE10, 0xFE19, 0xFE30, 0xFE52, 0xFE54, 0xFE66,
        0xFE68, 0xFE6B, 0xFF01, 0xFF60, 0xFFE0, 0xFFE6, 0x16FE0, 0x16FE4,
        0x16FF0, 0x16FF1, 0x17000, 0x187F7, 0x18800, 0x18CD5, 0x18CFF, 0x18D08,
        0x1AFF0, 0x1AFF3, 0x1AFF5, 0x1AFFB, 0x1AFFD, 0x1AFFE, 0x1B000, 0x1B122,
        0x1B132, 0x1B132, 0x1B150, 0x1B152, 0x1B155, 0x1B155, 0x1B164, 0x1B167,
        0x1B170, 0x1B2FB, 0x1D300, 0x1D356, 0x1D360, 0x1D376, 0x1F004, 0x1F004,
        0x1F0CF, 0x1F0CF, 0x1F18E, 0x1F18E, 0x1F191, 0x1F19A, 0x1F200, 0x1F202,
        0x1F210, 0x1F23B, 0x1F240, 0x1F248, 0x1F250, 0x1F251, 0x1F260, 0x1F265,
        0x1F300, 0x1F320, 0x1F32D, 0x1F335, 0x1F337, 0x1F37C, 0x1F37E, 0x1F393,
        0x1F3A0, 0x1F3CA, 0x1F3CF, 0x1F3D3, 0x1F3E0, 0x1F3F0, 0x1F3F4, 0x1F3F4,
        0x1F3F8, 0x1F43E, 0x1F440, 0x1F440, 0x1F442, 0x1F4FC, 0x1F4FF, 0x1F53D,
        0x1F54B, 0x1F54E, 0x1F550, 0x1F567, 0x1F57A, 0x1F57A, 0x1F595, 0x1F596,
        0x1F5A4, 0x1F5A4, 0x1F5FB, 0x1F64F, 0x1F680, 0x1F6C5, 0x1F6CC, 0x1F6CC,
        0x1F6D0, 0x1F6D2, 0x1F6D5, 0x1F6D7, 0x1F6DC, 0x1F6DF, 0x1F6EB, 0x1F6EC,
        0x1F6F4, 0x1F6FC, 0x1F7E0, 0x1F7EB, 0x1F7F0, 0x1F7F0, 0x1F90C, 0x1F93A,
        0x1F93C, 0x1F945, 0x1F947, 0x1F9FF, 0x1FA70, 0x1FA7C, 0x1FA80, 0x1FA89,
        0x1FA8F, 0x1FAC6, 0x1FACE, 0x1FADC, 0x1FADF, 0x1FAE9, 0x1FAF0, 0x1FAF8,
        0x20000, 0x2FFFD, 0x30000, 0x3FFFD
    ];

    /// <summary>
    ///     The columns of one Unicode scalar value (0, 1 or 2); a surrogate code point, which only a lone surrogate
    ///     gives, takes 1.
    /// </summary>
    public static int Of(int scalar)
    {
        if (scalar is >= 0x20 and < 0x7F)
        {
            return 1;
        }

        // Zero width first: some wide ranges hold nonspacing marks (U+302A–U+302D, U+3099–U+309A).
        switch (CharUnicodeInfo.GetUnicodeCategory(scalar))
        {
            case UnicodeCategory.NonSpacingMark:
            case UnicodeCategory.EnclosingMark:
            case UnicodeCategory.Control:
            case UnicodeCategory.LineSeparator:
            case UnicodeCategory.ParagraphSeparator:
                return 0;
            case UnicodeCategory.Format:
                return scalar == 0x00AD ? 1 : 0;
        }

        if (scalar is >= 0x1160 and <= 0x11FF or >= 0xD7B0 and <= 0xD7FF)
        {
            return 0;
        }

        return IsWide(scalar) ? 2 : 1;
    }

    /// <summary>The columns of <paramref name="text" />: the sum over its scalars, a lone surrogate counting 1.</summary>
    public static int Of(ReadOnlySpan<char> text)
    {
        var columns = 0;
        for (var i = 0; i < text.Length;)
        {
            // A run of printable ASCII takes one column per character.
            var run = text[i..].IndexOfAnyExceptInRange(' ', '~');
            if (run < 0)
            {
                return columns + text.Length - i;
            }

            columns += run;
            i += run;
            if (Rune.DecodeFromUtf16(text[i..], out var rune, out var consumed) == OperationStatus.Done)
            {
                columns += Of(rune.Value);
                i += consumed;
            }
            else
            {
                columns += Of(text[i]);
                i++;
            }
        }

        return columns;
    }

    /// <summary>
    ///     The length in UTF-16 code units of the grapheme cluster at the start of <paramref name="text" />; 0 for empty
    ///     text.
    /// </summary>
    public static int ClusterLength(ReadOnlySpan<char> text)
    {
        return text.IsEmpty ? 0 : Math.Max(1, StringInfo.GetNextTextElementLength(text));
    }

    /// <summary>
    ///     The length in UTF-16 code units of the longest prefix of <paramref name="text" /> that is made of whole grapheme
    ///     clusters and takes at most <paramref name="columns" /> columns. It stops at the first cluster that does not fit,
    ///     so a wide character at the edge is left out even though a column stays empty.
    /// </summary>
    public static int PrefixLength(ReadOnlySpan<char> text, int columns)
    {
        var length = 0;
        var used = 0;
        while (length < text.Length)
        {
            // Within a run of printable ASCII every character is a cluster of one column, except perhaps the last one,
            // which a following combining mark, joiner or variation selector may extend.
            var run = text[length..].IndexOfAnyExceptInRange(' ', '~');
            var single = run < 0 ? text.Length - length : run - 1;
            if (single > 0)
            {
                var fit = Math.Clamp(columns - used, 0, single);
                length += fit;
                used += fit;

                if (fit < single)
                {
                    break;
                }

                continue;
            }

            var cluster = ClusterLength(text[length..]);
            used += Of(text.Slice(length, cluster));

            if (used > columns)
            {
                break;
            }

            length += cluster;
        }

        return length;
    }

    private static bool IsWide(int scalar)
    {
        var wide = Wide;

        if (scalar < wide[0])
        {
            return false;
        }

        var low = 0;
        var high = wide.Length / 2 - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;

            if (scalar < wide[2 * middle])
            {
                high = middle - 1;
            }
            else if (scalar > wide[2 * middle + 1])
            {
                low = middle + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }
}