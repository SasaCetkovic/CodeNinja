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
/// Printable characters insert at the cursor (not with Alt); Backspace, Delete, ←/→, Home/End and Ctrl+A/Ctrl+E edit,
/// stepping over a surrogate pair as one character; Enter submits;
/// Ctrl+D on an empty line ends input; Ctrl+C clears a typed line and, on an empty one, interrupts. Input wider than
/// the terminal scrolls horizontally on its one row, and the width is read again at every redraw. With the list shown,
/// ↑/↓ move the highlight (wrapping around; at most <see cref="MaxRows"/> rows show, scrolled to keep the highlight
/// visible), Tab accepts, Enter accepts unless the token already equals the highlighted item (then it
/// submits), and Esc hides the list until the token changes. The list is erased before the line is submitted.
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
                _cursor -= CharLengthBefore(_cursor);
            }
            else if (key.Key == ConsoleKey.RightArrow)
            {
                _cursor += CharLengthAt(_cursor);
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
                int length = CharLengthBefore(_cursor);
                _text = _text.Remove(_cursor - length, length);
                _cursor -= length;
            }
            else if (key.Key == ConsoleKey.Delete)
            {
                if (_cursor == _text.Length) continue;
                _text = _text.Remove(_cursor, CharLengthAt(_cursor));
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

    /// <summary>The UTF-16 length of the character ending at <paramref name="index"/>: 2 for a surrogate pair, 0 at the start.</summary>
    private int CharLengthBefore(int index) =>
        index == 0 ? 0 : index >= 2 && char.IsSurrogatePair(_text[index - 2], _text[index - 1]) ? 2 : 1;

    /// <summary>The UTF-16 length of the character starting at <paramref name="index"/>: 2 for a surrogate pair, 0 at the end.</summary>
    private int CharLengthAt(int index) =>
        index >= _text.Length ? 0 : index + 1 < _text.Length && char.IsSurrogatePair(_text[index], _text[index + 1]) ? 2 : 1;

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
    /// Redraws the prompt row (scrolled so the cursor is visible), the list under it, and puts the cursor back.
    /// </summary>
    private void Render()
    {
        int width = Math.Max(2, _width());
        string prompt = _prompt;
        int maxPrompt = Math.Max(0, width - 1 - MinInputColumns);
        if (prompt.Length > maxPrompt) prompt = prompt[..maxPrompt];
        int columns = Math.Max(1, width - 1 - prompt.Length);

        _scroll = Math.Min(_scroll, Math.Max(0, _text.Length - columns));
        if (_cursor < _scroll) _scroll = _cursor;
        if (_cursor > _scroll + columns) _scroll = _cursor - columns;
        string visible = _text.Substring(_scroll, Math.Min(columns, _text.Length - _scroll));

        var output = new StringBuilder();
        output.Append('\r').Append(prompt).Append(visible).Append(ClearLineEnd);
        int rows = 0;
        if (_list is { } list)
        {
            var shown = list.Items.Skip(_top).Take(MaxRows).ToArray();
            int itemWidth = shown.Max(s => DisplayText.Safe(s.Item).Length);
            for (int i = _top; i < _top + shown.Length; i++)
            {
                output.Append("\r\n").Append(Row(list.Items[i], itemWidth, width - 1, i == _highlight)).Append(ClearLineEnd);
                rows++;
            }
        }
        output.Append(ClearScreenEnd);
        if (rows > 0) output.Append("\u001b[").Append(rows).Append('A');
        output.Append('\r');
        int column = prompt.Length + _cursor - _scroll;
        if (column > 0) output.Append("\u001b[").Append(column).Append('C');
        _write(output.ToString());
    }

    /// <summary><c>&lt;item&gt;  &lt;description&gt;</c>, made safe and cut to <paramref name="width"/>; inverse when highlighted.</summary>
    private static string Row(Suggestion suggestion, int itemWidth, int width, bool highlighted)
    {
        string item = DisplayText.Safe(suggestion.Item);
        string description = DisplayText.Safe(suggestion.Description);
        string line = description.Length == 0 ? item : item.PadRight(itemWidth) + "  " + description;
        line = ToolActivityRenderer.Fit(line, width);
        if (highlighted)
        {
            return Inverse + line + Reset;
        }

        int split = Math.Min(item.Length, line.Length);
        return split == line.Length ? line : line[..split] + Dim + line[split..] + Reset;
    }
}
