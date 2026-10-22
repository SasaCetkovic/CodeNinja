using System.Text.RegularExpressions;

namespace CodeNinja.Cli;

/// <summary>
///     A dialog an interactive <c>claude</c> shows before it starts, read from its pane: the screen text, the option labels
///     in screen order, the option the cursor is on, and its key: the text right above the options (the question) and the
///     labels, which tells one dialog from another however the cursor moves or the rest of the screen changes.
/// </summary>
internal sealed record ClaudeDialog(string Screen, IReadOnlyList<string> Options, int Current, string Key)
{
    /// <summary>The keys that move the cursor to option <paramref name="option" /> and confirm it: <c>Up</c> or <c>Down</c> per step, then <c>Enter</c>.</summary>
    public IReadOnlyList<string> KeysFor(int option)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(option);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(option, Options.Count);
        var step = option > Current ? "Down" : "Up";

        return [.. Enumerable.Repeat(step, Math.Abs(option - Current)), "Enter"];
    }
}

/// <summary>
///     Reads a dialog off a captured <c>claude</c> screen (<c>capture-pane -p</c>). The footer is the last line holding
///     <c>Enter to confirm</c>; the options are in the run of non-blank lines directly above it (blank lines right above the
///     footer skipped), which must hold a line that starts with <c>❯</c>, the cursor: that line and the lines next to it
///     whose text starts in its label's column. A label is the line trimmed, without <c>❯</c> and without a leading
///     <c>&lt;n&gt;. </c>. Box borders (<c>│</c>) around a line are ignored. A screen without such an option list is no dialog.
///     The question is the lines of that run above the options, or, when the options are the whole run, the paragraph of
///     non-blank lines above it.
/// </summary>
internal static partial class ClaudeDialogScreen
{
    private const string _Footer = "Enter to confirm";
    private const char _Cursor = '❯';

    /// <summary>Whether <paramref name="screen" /> shows the footer of a dialog, readable as one or not.</summary>
    public static bool HasFooter(string? screen)
    {
        return screen?.Contains(_Footer, StringComparison.Ordinal) == true;
    }

    /// <summary>The dialog on <paramref name="screen" />; null when it shows none.</summary>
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

        var question = Question(lines, start, first);
        var key = string.Join('\n', question.Select(line => line.Trim()).Concat(options));

        return new ClaudeDialog(screen.TrimEnd(), options, cursor - first, key);
    }

    /// <summary>
    ///     The lines above the options at <paramref name="first" />: those of their run, which starts at
    ///     <paramref name="start" />, else the nearest paragraph of non-blank lines above the run.
    /// </summary>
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

    /// <summary>The line with the cursor in lines <paramref name="start" /> to <paramref name="end" />; null when none has it.</summary>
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

    /// <summary>The column the cursor line's text starts in, after the cursor and the spaces that follow it.</summary>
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

    /// <summary>The column a line's text starts in.</summary>
    private static int Indent(string line)
    {
        return line.Length - line.TrimStart().Length;
    }

    /// <summary>The option's label: trimmed, without the cursor and a leading <c>&lt;n&gt;. </c>.</summary>
    private static string Label(string line)
    {
        var text = line.Trim();
        if (text.StartsWith(_Cursor))
        {
            text = text[1..].TrimStart();
        }

        return OptionNumber().Replace(text, string.Empty, 1).Trim();
    }

    /// <summary>The line without box borders (<c>│</c>) at its ends; their columns stay as spaces, so indents keep lining up.</summary>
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
