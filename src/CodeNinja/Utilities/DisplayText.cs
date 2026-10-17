using System.Globalization;
using System.Text;

namespace CodeNinja.Utilities;

/// <summary>
///     The one display rule for settings text shown to the user: the file path, key and message of every
///     exception whose message or other properties may be shown to the user, MCP names (server, <c>${VAR}</c>, env and
///     header names, <c>tools</c> sub-keys and unknown MCP keys) in stderr warnings and diagnostics records, the
///     <c>.mcp.json</c> file path in its skip warning and that warning's <c>mcp</c> diagnostics record, etc.
/// </summary>
public static class DisplayText
{
    /// <summary>
    ///     Makes settings text safe to show; applying it again to its own output changes nothing. Line endings, as
    ///     <see cref="string.ReplaceLineEndings(string)" /> defines them (CR, LF, CRLF, FF, NEL, LS, PS), become one space.
    ///     Then every remaining Unicode scalar value in category Control (C0, DEL, C1) or Format (for example bidi
    ///     controls, zero-width characters, BOM and tag characters) becomes one <c>_</c>; a surrogate pair is one scalar.
    ///     That includes joiners between emoji: the zero-width joiner (U+200D) is a format character, so a family emoji
    ///     sequence shows its parts separated by <c>_</c>. Only Control and Format characters are replaced; everything
    ///     else, including printable non-ASCII text, emoji, combining marks and lone surrogates, is kept, so a label does
    ///     not rule out look-alike names (for example Latin and Cyrillic letters that render the same). The label is lossy,
    ///     so distinct names can share one; it is for output only, and stored names, keys and tool aliases never change.
    /// </summary>
    public static string Safe(string name)
    {
        // Printable ASCII holds no line ending and no Control or Format character: nothing to replace.
        if (!name.AsSpan().ContainsAnyExceptInRange(' ', '~'))
        {
            return name;
        }

        var text = name.ReplaceLineEndings(" ");
        var builder = new StringBuilder(text.Length);

        for (var i = 0; i < text.Length;)
        {
            var length = char.IsSurrogatePair(text, i) ? 2 : 1;
            if (CharUnicodeInfo.GetUnicodeCategory(text, i) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(text, i, length);
            }

            i += length;
        }

        return builder.ToString();
    }

    /// <summary>
    ///     The text on one line: its lines (split at CR and LF) trimmed, blank ones dropped, and the rest joined by one
    ///     space. Used for exception messages and reasons inside one-line results and status lines.
    /// </summary>
    public static string OneLine(string text)
    {
        if (!text.AsSpan().ContainsAny('\r', '\n'))
        {
            return text.Trim();
        }

        return string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
