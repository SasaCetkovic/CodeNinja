using System.Text.RegularExpressions;

namespace CodeNinja.Cli;

internal sealed record ClaudeDialog(string Screen, IReadOnlyList<string> Options, int Current, string Key)
{
    public IReadOnlyList<string> KeysFor(int option)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(option);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(option, Options.Count);
        var step = option > Current ? "Down" : "Up";

        return [.. Enumerable.Repeat(step, Math.Abs(option - Current)), "Enter"];
    }
}

internal static partial class ClaudeDialogScreen
{
    private const string _Footer = "Enter to confirm";
    private const char _Cursor = '❯';

    public static bool HasFooter(string? screen)
    {
        return screen?.Contains(_Footer, StringComparison.Ordinal) == true;
    }

    public static ClaudeDialog? Parse(string? screen)
    {
        if (string.IsNullOrEmpty(screen))
        {
            return null;
        }

        var lines = screen.ReplaceLineEndings("\n").Split('\n').Select(Unboxed).ToList();
        var footer = lines.FindLastIndex(line => line.Contains(_Footer, StringComparison.Ordinal));
        if (footer < 1)
        {
            return null;
        }

        var end = footer - 1;
        while (end >= 0 && string.IsNullOrWhiteSpace(lines[end]))
        {
            end--;
        }

        var start = end;
        while (start > 0 && !string.IsNullOrWhiteSpace(lines[start - 1]))
        {
            start--;
        }

        if (end < 0 || FindCursor(lines, start, end) is not { } cursor)
        {
            return null;
        }

        var column = LabelColumn(lines[cursor]);
        var first = cursor;
        while (first > start && Indent(lines[first - 1]) == column)
        {
            first--;
        }

        var last = cursor;
        while (last < end && Indent(lines[last + 1]) == column)
        {
            last++;
        }

        var options = new List<string>();
        for (var i = first; i <= last; i++)
        {
            var label = Label(lines[i]);
            if (label.Length == 0)
            {
                return null;
            }

            options.Add(label);
        }

        // Moving the cursor or redrawing the rest of the pane must not change the dialog's identity.
        var question = Question(lines, start, first);
        var key = string.Join('\n', question.Select(line => line.Trim()).Concat(options));

        return new ClaudeDialog(screen.TrimEnd(), options, cursor - first, key);
    }

    // Claude sometimes leaves a blank line between the question and its options.
    private static List<string> Question(List<string> lines, int start, int first)
    {
        if (start < first)
        {
            return lines.GetRange(start, first - start);
        }

        var end = start - 1;
        while (end >= 0 && string.IsNullOrWhiteSpace(lines[end]))
        {
            end--;
        }

        var top = end;
        while (top > 0 && !string.IsNullOrWhiteSpace(lines[top - 1]))
        {
            top--;
        }

        return end < 0 ? [] : lines.GetRange(top, end - top + 1);
    }

    private static int? FindCursor(List<string> lines, int start, int end)
    {
        for (var i = start; i <= end; i++)
        {
            if (lines[i].TrimStart().StartsWith(_Cursor))
            {
                return i;
            }
        }

        return null;
    }

    private static int LabelColumn(string line)
    {
        var cursor = line.IndexOf(_Cursor, StringComparison.Ordinal);
        var column = cursor + 1;
        while (column < line.Length && line[column] == ' ')
        {
            column++;
        }

        return column;
    }

    private static int Indent(string line)
    {
        return line.Length - line.TrimStart().Length;
    }

    private static string Label(string line)
    {
        var text = line.Trim();
        if (text.StartsWith(_Cursor))
        {
            text = text[1..].TrimStart();
        }

        return OptionNumber().Replace(text, string.Empty, 1).Trim();
    }

    // Preserve the left border's width so option labels stay aligned.
    private static string Unboxed(string line)
    {
        var trimmed = line.TrimEnd();
        if (trimmed.EndsWith('│'))
        {
            trimmed = trimmed[..^1].TrimEnd();
        }

        var left = trimmed.IndexOf('│');
        return left >= 0 && trimmed[..left].Trim().Length == 0 ? new string(' ', left + 1) + trimmed[(left + 1)..] : trimmed;
    }

    [GeneratedRegex(@"^\d+\.\s+", RegexOptions.CultureInvariant)]
    private static partial Regex OptionNumber();
}
