using System.Globalization;
using System.Text;

namespace CodeNinja.Utilities;

public static class DisplayText
{
    // Use only for display. Different names can share a label, and printable look-alikes remain.
    public static string Safe(string name)
    {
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

    public static string OneLine(string text)
    {
        if (!text.AsSpan().ContainsAny('\r', '\n'))
        {
            return text.Trim();
        }

        return string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
