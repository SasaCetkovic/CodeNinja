using System.Globalization;
using System.Text;
using CodeNinja.Config;

namespace CodeNinja.Cli;

/// <summary>One row of the suggestion list: the text accepting it inserts, and what it is.</summary>
public sealed record Suggestion(string Item, string Description = "");

/// <summary>
/// The suggestions for the token at the cursor: the token's range in the line (<paramref name="Start"/> inclusive,
/// <paramref name="End"/> exclusive), the matching items in the order shown, and whether accepting one adds a space.
/// Accepting replaces the whole range with the item.
/// </summary>
public sealed record SuggestionList(int Start, int End, IReadOnlyList<Suggestion> Items, bool AppendSpace);

/// <summary>Supplies the <see cref="LineEditor"/> with suggestions as the user types.</summary>
public interface ISuggestionSource
{
    /// <summary>Called once before each prompt is read; drops anything listed for the previous prompt.</summary>
    void BeginPrompt();

    /// <summary>The suggestions for the token at <paramref name="cursor"/>, or null when there are none.</summary>
    SuggestionList? Suggest(string line, int cursor);
}

/// <summary>How <see cref="LineEditor.ReadLine"/> ended.</summary>
public enum LineEditorOutcome
{
    /// <summary>Enter submitted the line.</summary>
    Submitted,

    /// <summary>Ctrl+D on an empty line.</summary>
    EndOfInput,

    /// <summary>Ctrl+C on an empty line.</summary>
    Interrupted
}

/// <summary>
/// A one-row line editor for an interactive terminal, with a live suggestion list under the input. It reads keys from
/// a key source and writes ANSI output through a writer, so it runs without a console.
/// </summary>
/// <remarks>
/// Printable characters insert at the cursor (not with Alt), one UTF-16 code unit per key; Backspace, Delete, ←/→,
/// Home/End and Ctrl+A/Ctrl+E edit, Backspace, Delete, ← and → stepping over a whole grapheme cluster of the line (a
/// letter with its marks, an emoji sequence); Enter submits;
/// Ctrl+D on an empty line ends input; Ctrl+C clears a typed line and, on an empty one, interrupts. Input wider than
/// the terminal scrolls horizontally on its one row, and the width is read again at every redraw. The row, the cursor
/// position and the suggestion rows are measured in terminal columns (<see cref="DisplayWidth"/>: a wide character
/// such as a CJK ideograph or an emoji takes two, a combining mark none), and the visible input starts at a grapheme
/// cluster boundary. An edit that joins the characters around the cursor can leave it inside a cluster: typing (a
/// letter before a bare mark, a ZWJ between two emoji) or deleting what separated them; the editing keys then step
/// to the nearest boundary on either side. With the list shown, ↑/↓ move the highlight (wrapping around; at most
/// <see cref="MaxRows"/> rows show, scrolled to keep the highlight visible), Tab accepts, Enter accepts unless the
/// token already equals the highlighted item (then it submits), and Esc hides the list until the token changes. The
/// list is erased before the line is submitted.
/// </remarks>
public sealed class LineEditor
{
    /// <summary>The most suggestion rows shown at once; a longer list scrolls to keep the highlight visible.</summary>
    public const int MaxRows = 8;

    // The fewest input columns kept beside a long prompt.
    private const int MinInputColumns = 8;

    private const string Inverse = "\u001b[7m";
    private const string Dim = "\u001b[2m";
    private const string Reset = "\u001b[0m";
    private const string ClearLineEnd = "\u001b[K";
    private const string ClearScreenEnd = "\u001b[J";

    private readonly Func<ConsoleKeyInfo> _readKey;
    private readonly Action<string> _write;
    private readonly Func<int> _width;
    private readonly ISuggestionSource? _suggestions;

    private string _prompt = string.Empty;
    private string _text = string.Empty;
    private int _cursor;
    private int _scroll;
    private SuggestionList? _list;
    private int _highlight;
    // The index of the first list item shown.
    private int _top;
    // The token the highlight belongs to, and the token Esc hid the list for; "<start>:<token>".
    private string? _listToken;
    private string? _dismissedToken;

    /// <param name="readKey">Reads the next key without echoing it.</param>
    /// <param name="write">Writes output to the terminal.</param>
    /// <param name="width">The terminal width in columns, read at every redraw.</param>
    /// <param name="suggestions">The suggestion source; none shows no list.</param>
    public LineEditor(Func<ConsoleKeyInfo> readKey, Action<string> write, Func<int> width, ISuggestionSource? suggestions = null)
    {
        _readKey = readKey ?? throw new ArgumentNullException(nameof(readKey));
        _write = write ?? throw new ArgumentNullException(nameof(write));
        _width = width ?? throw new ArgumentNullException(nameof(width));
        _suggestions = suggestions;
    }

    /// <summary>The line as typed so far.</summary>
    public string Text => _text;

    /// <summary>The cursor's index in <see cref="Text"/>.</summary>
    public int Cursor => _cursor;

    /// <summary>The suggestion list on screen, or null when none is shown.</summary>
    public SuggestionList? List => _list;

    /// <summary>The index of the highlighted row of <see cref="List"/>.</summary>
    public int Highlight => _highlight;

    /// <summary>The index of the first item of <see cref="List"/> shown; at most <see cref="MaxRows"/> rows show.</summary>
    public int Top => _top;

    /// <summary>
    /// Reads one line after <paramref name="prompt"/>, which is already on screen at the start of the cursor's row and is
    /// redrawn with the input. Returns the line for <see cref="LineEditorOutcome.Submitted"/>, otherwise null. Calls the
    /// source's <see cref="ISuggestionSource.BeginPrompt"/> first; an exception from the source shows no list.
    /// </summary>
    public (LineEditorOutcome Outcome, string? Line) ReadLine(string prompt)
    {
        _prompt = prompt ?? string.Empty;
        _text = string.Empty;
        _cursor = 0;
        _scroll = 0;
        _list = null;
        _listToken = null;
        _dismissedToken = null;
        _highlight = 0;
        _top = 0;
        try
        {
            _suggestions?.BeginPrompt();
        }
        catch (Exception)
        {
            // A failing source only means no suggestions.
        }

        while (true)
        {
            var key = _readKey();
            char c = key.KeyChar;
            bool control = (key.Modifiers & ConsoleModifiers.Control) != 0;

            if (key.Key == ConsoleKey.Enter || c is '\r' or '\n')
            {
                if (_list is { } list && !TokenEquals(list, list.Items[_highlight].Item))
                {
                    Accept(list);
                }
                else
                {
                    Finish("\r\n");
                    return (LineEditorOutcome.Submitted, _text);
                }
            }
            else if (c == '\u0003' || (control && key.Key == ConsoleKey.C))
            {
                if (_text.Length == 0)
                {
                    Finish("\r\n");
                    return (LineEditorOutcome.Interrupted, null);
                }
                _text = string.Empty;
                _cursor = 0;
                _dismissedToken = null;
            }
            else if (c == '\u0004' || (control && key.Key == ConsoleKey.D))
            {
                if (_text.Length == 0)
                {
                    Finish(string.Empty);
                    return (LineEditorOutcome.EndOfInput, null);
                }
                continue;
            }
            else if (key.Key == ConsoleKey.Tab || c == '\t')
            {
                if (_list is not { } list) continue;
                Accept(list);
            }
            else if (key.Key == ConsoleKey.Escape || c == '\u001b')
            {
                if (_list is null) continue;
                _dismissedToken = _listToken;
            }
            else if (key.Key == ConsoleKey.UpArrow || key.Key == ConsoleKey.DownArrow)
            {
                if (_list is not { } list) continue;
                int step = key.Key == ConsoleKey.UpArrow ? -1 : 1;
                _highlight = (_highlight + step + list.Items.Count) % list.Items.Count;
                ScrollToHighlight();
                Render();
                continue;
            }
            else if (key.Key == ConsoleKey.LeftArrow)
            {
                _cursor -= ClusterLengthBefore(_cursor);
            }
            else if (key.Key == ConsoleKey.RightArrow)
            {
                _cursor += ClusterLengthAt(_cursor);
            }
            else if (key.Key == ConsoleKey.Home || c == '\u0001' || (control && key.Key == ConsoleKey.A))
            {
                _cursor = 0;
            }
            else if (key.Key == ConsoleKey.End || c == '\u0005' || (control && key.Key == ConsoleKey.E))
            {
                _cursor = _text.Length;
            }
            else if (key.Key == ConsoleKey.Backspace || c is '\b' or '\u007f')
            {
                if (_cursor == 0) continue;
                int length = ClusterLengthBefore(_cursor);
                _text = _text.Remove(_cursor - length, length);
                _cursor -= length;
            }
            else if (key.Key == ConsoleKey.Delete)
            {
                if (_cursor == _text.Length) continue;
                _text = _text.Remove(_cursor, ClusterLengthAt(_cursor));
            }
            else if (c != '\0' && !char.IsControl(c) && (key.Modifiers & ConsoleModifiers.Alt) == 0)
            {
                _text = _text.Insert(_cursor, c.ToString());
                _cursor++;
            }
            else
            {
                continue;
            }

            UpdateList();
            Render();
        }
    }

    /// <summary>
    /// The UTF-16 length from the last grapheme cluster boundary of the whole line before <paramref name="index"/> to
    /// it; 0 at the start. The boundaries are those <see cref="Scroll"/> uses, found by walking the line from its start.
    /// </summary>
    private int ClusterLengthBefore(int index)
    {
        if (index <= 0) return 0;
        int start = 0;
        for (int next; (next = start + DisplayWidth.ClusterLength(_text.AsSpan(start))) < index; start = next)
        {
        }
        return index - start;
    }

    /// <summary>
    /// The UTF-16 length from <paramref name="index"/> to the first grapheme cluster boundary of the whole line after
    /// it; 0 at the end.
    /// </summary>
    private int ClusterLengthAt(int index)
    {
        if (index >= _text.Length) return 0;
        int end = 0;
        while (end <= index)
        {
            end += DisplayWidth.ClusterLength(_text.AsSpan(end));
        }
        return end - index;
    }

    private string Token(SuggestionList list) => _text[list.Start..list.End];

    private bool TokenEquals(SuggestionList list, string item) =>
        string.Equals(Token(list), item, StringComparison.OrdinalIgnoreCase);

    /// <summary>Replaces the token with the highlighted item (and a space, for commands and arguments).</summary>
    private void Accept(SuggestionList list)
    {
        string insert = list.Items[_highlight].Item + (list.AppendSpace ? " " : string.Empty);
        _text = _text[..list.Start] + insert + _text[list.End..];
        _cursor = list.Start + insert.Length;
        _dismissedToken = null;
    }

    /// <summary>Asks the source for the token at the cursor; keeps the highlight while the token stays the same.</summary>
    private void UpdateList()
    {
        _list = null;
        SuggestionList? suggested;
        try
        {
            suggested = _suggestions?.Suggest(_text, _cursor);
        }
        catch (Exception)
        {
            // A failing source only means no list.
            suggested = null;
        }
        if (suggested is not { Items.Count: > 0 } list ||
            list.Start < 0 || list.End > _text.Length || list.Start > list.End)
        {
            _listToken = null;
            _dismissedToken = null;
            return;
        }

        string token = list.Start.ToString(CultureInfo.InvariantCulture) + ":" + _text[list.Start..list.End];
        if (token == _dismissedToken)
        {
            return;
        }
        _dismissedToken = null;
        if (token != _listToken)
        {
            _listToken = token;
            _highlight = 0;
            _top = 0;
        }

        _list = list;
        _highlight = Math.Min(_highlight, list.Items.Count - 1);
        ScrollToHighlight();
    }

    /// <summary>Moves the visible window of rows so that it holds the highlighted item.</summary>
    private void ScrollToHighlight()
    {
        if (_list is not { } list) return;
        if (_highlight < _top) _top = _highlight;
        if (_highlight >= _top + MaxRows) _top = _highlight - MaxRows + 1;
        _top = Math.Clamp(_top, 0, Math.Max(0, list.Items.Count - MaxRows));
    }

    /// <summary>Erases the list, leaves the input row as it is and writes <paramref name="end"/>.</summary>
    private void Finish(string end)
    {
        _list = null;
        Render();
        if (end.Length > 0) _write(end);
    }

    /// <summary>
    /// Redraws the prompt row (scrolled so the cursor is visible), the list under it, and puts the cursor back. No row
    /// takes more than <c>width - 1</c> columns; the cursor column is the width of the prompt plus the input shown
    /// before the cursor.
    /// </summary>
    private void Render()
    {
        int width = Math.Max(2, _width());
        string prompt = _prompt;
        int maxPrompt = Math.Max(0, width - 1 - MinInputColumns);
        if (DisplayWidth.Of(prompt) > maxPrompt) prompt = prompt[..DisplayWidth.PrefixLength(prompt, maxPrompt)];
        int promptColumns = DisplayWidth.Of(prompt);
        int columns = Math.Max(1, width - 1 - promptColumns);

        Scroll(columns);
        ReadOnlySpan<char> rest = _text.AsSpan(_scroll);
        int shown = DisplayWidth.PrefixLength(rest, columns);
        string visible = rest[..shown].ToString();

        var output = new StringBuilder();
        output.Append('\r').Append(prompt).Append(visible).Append(ClearLineEnd);
        int rows = 0;
        if (_list is { } list)
        {
            var items = list.Items.Skip(_top).Take(MaxRows).ToArray();
            int itemWidth = items.Max(s => DisplayWidth.Of(DisplayText.Safe(s.Item)));
            for (int i = _top; i < _top + items.Length; i++)
            {
                output.Append("\r\n").Append(Row(list.Items[i], itemWidth, width - 1, i == _highlight)).Append(ClearLineEnd);
                rows++;
            }
        }
        output.Append(ClearScreenEnd);
        if (rows > 0) output.Append("\u001b[").Append(rows).Append('A');
        output.Append('\r');
        // The input shown before the cursor; the cursor is past the shown part only when not even its own cluster fits.
        int column = promptColumns + DisplayWidth.Of(rest[..Math.Clamp(_cursor - _scroll, 0, shown)]);
        if (column > 0) output.Append("\u001b[").Append(column).Append('C');
        _write(output.ToString());
    }

    /// <summary>
    /// Moves <see cref="_scroll"/>, the text index where the visible input starts, so that the cursor is within
    /// <paramref name="columns"/> columns of it. It always lands on a grapheme cluster boundary, and never leaves
    /// columns empty that text before it could fill.
    /// </summary>
    private void Scroll(int columns)
    {
        // The start of every cluster, then the end of the text.
        var bounds = new List<int>();
        for (int i = 0; i < _text.Length; i += DisplayWidth.ClusterLength(_text.AsSpan(i)))
        {
            bounds.Add(i);
        }
        bounds.Add(_text.Length);
        int last = bounds.Count - 1;

        // The cluster that starts at or holds an index: an edit that joins the characters around the cursor (typing, or
        // deleting what separated them) can leave it inside one.
        int ClusterOf(int index)
        {
            int found = bounds.BinarySearch(Math.Clamp(index, 0, _text.Length));
            return found >= 0 ? found : ~found - 1;
        }
        int Columns(int cluster) => DisplayWidth.Of(_text.AsSpan(bounds[cluster], bounds[cluster + 1] - bounds[cluster]));

        int start = ClusterOf(_scroll);

        // Not after the first boundary from which the rest of the text fits, so a shortened line refills the row.
        int fits = last;
        for (int used = 0; fits > 0 && (used += Columns(fits - 1)) <= columns; fits--)
        {
        }
        start = Math.Min(start, fits);

        int cursor = ClusterOf(_cursor);
        if (cursor < start) start = cursor;

        // Forward, a cluster at a time, until the text up to the cursor fits; a cluster holding the cursor counts whole.
        int end = _cursor > bounds[cursor] ? bounds[cursor + 1] : _cursor;
        int before = DisplayWidth.Of(_text.AsSpan(bounds[start], end - bounds[start]));
        while (before > columns && start < cursor)
        {
            before -= Columns(start);
            start++;
        }
        _scroll = bounds[start];
    }

    /// <summary>
    /// <c>&lt;item&gt;  &lt;description&gt;</c>, made safe, the item padded to <paramref name="itemWidth"/> columns and
    /// the row cut to <paramref name="width"/> columns; inverse when highlighted.
    /// </summary>
    private static string Row(Suggestion suggestion, int itemWidth, int width, bool highlighted)
    {
        string item = DisplayText.Safe(suggestion.Item);
        string description = DisplayText.Safe(suggestion.Description);
        string line = description.Length == 0
            ? item
            : item + new string(' ', Math.Max(0, itemWidth - DisplayWidth.Of(item))) + "  " + description;
        line = ToolActivityRenderer.Fit(line, width);
        if (highlighted)
        {
            return Inverse + line + Reset;
        }

        int split = Math.Min(item.Length, line.Length);
        return split == line.Length ? line : line[..split] + Dim + line[split..] + Reset;
    }
}
