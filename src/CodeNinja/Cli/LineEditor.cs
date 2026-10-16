using System.Globalization;
using System.Text;
using CodeNinja.Config;

namespace CodeNinja.Cli;

/// <summary>One row of the suggestion list: the text accepting it inserts, and what it is.</summary>
public sealed record Suggestion(string Item, string Description = "");

/// <summary>
///     The suggestions for the token at the cursor: the token's range in the line (<paramref name="Start" /> inclusive,
///     <paramref name="End" /> exclusive), the matching items in the order shown, and whether accepting one adds a space.
///     Accepting replaces the whole range with the item.
/// </summary>
public sealed record SuggestionList(int Start, int End, IReadOnlyList<Suggestion> Items, bool AppendSpace);

/// <summary>Supplies the <see cref="LineEditor" /> with suggestions as the user types.</summary>
public interface ISuggestionSource
{
    /// <summary>Called once before each prompt is read; drops anything listed for the previous prompt.</summary>
    void BeginPrompt();

    /// <summary>The suggestions for the token at <paramref name="cursor" />, or null when there are none.</summary>
    SuggestionList? Suggest(string line, int cursor);
}

/// <summary>How <see cref="LineEditor.ReadLine" /> ended.</summary>
public enum LineEditorOutcome
{
    /// <summary>Enter submitted the line.</summary>
    Submitted,

    /// <summary>Ctrl+D on an empty line.</summary>
    EndOfInput,

    /// <summary>Ctrl+C on an empty line.</summary>
    Interrupted
}

/// <summary>What <see cref="LineEditor.ReadLine" /> read: how it ended, and the line when it was submitted.</summary>
public readonly record struct LineEditorResult(LineEditorOutcome Outcome, string? Line);

/// <summary>
///     A one-row line editor for an interactive terminal, with a live suggestion list under the input. It reads keys from
///     a key source and writes ANSI output through a writer, so it runs without a console.
/// </summary>
/// <remarks>
///     Printable characters insert at the cursor (not with Alt), one UTF-16 code unit per key; Backspace, Delete, ←/→,
///     Home/End and Ctrl+A/Ctrl+E edit, Backspace, Delete, ← and → stepping over a whole grapheme cluster of the line (a
///     letter with its marks, an emoji sequence); Enter submits;
///     Ctrl+D on an empty line ends input; Ctrl+C clears a typed line and, on an empty one, interrupts. Input wider than
///     the terminal scrolls horizontally on its one row, and the width is read again at every redraw. The row, the cursor
///     position and the suggestion rows are measured in terminal columns (<see cref="DisplayWidth" />: a wide character
///     such as a CJK ideograph or an emoji takes two, a combining mark none), and the visible input starts at a grapheme
///     cluster boundary. An edit that joins the characters around the cursor can leave it inside a cluster: typing (a
///     letter before a bare mark, a ZWJ between two emoji) or deleting what separated them; the editing keys then step
///     to the nearest boundary on either side. With the list shown, ↑/↓ move the highlight (wrapping around; at most
///     <see cref="MaxRows" /> rows show, scrolled to keep the highlight visible), Tab accepts, Enter accepts unless the
///     token already equals the highlighted item (then it submits), and Esc hides the list until the token changes. The
///     list is erased before the line is submitted.
///     <para>
///         With no list shown, ↑ and ↓ recall the history given to the constructor (oldest first; the caller records
///         submitted lines in it between reads): ↑ shows the previous entry whatever is typed, keeping the typed text as the
///         draft, the newest entry after the history, that ↓ returns to; ↑ at the oldest entry and ↓ at the draft change
///         nothing. A recalled entry is shown by the row's rules below, with the cursor at its end, and edits like typed text;
///         moving away and back shows the entry as submitted. A recalled line opens no list, as if Esc had hidden it, so the
///         next ↑/↓ goes on through history; the first edit of the line brings the list back. Ctrl+C clearing the line, and
///         each read, leave the navigation, so the next ↑ shows the newest entry.
///     </para>
///     <para>
///         Two keys call hooks given to the constructor, and do nothing without them (a complete <c>ESC [ Z</c> is still
///         consumed, not typed as <c>[Z</c>; only an incomplete sequence is replayed as typed). Shift+Tab (a Tab key with the
///         Shift modifier, or the sequence <c>ESC [ Z</c>, read ahead like the paste markers only while keys are available) calls
///         the rotate hook and redraws the row with the prompt it returns (nothing happens when it returns null); the text,
///         the cursor and any list shown stay, and Tab alone keeps its meaning. Ctrl+G (or a <c>\a</c> character) clears the row and calls the editor hook with the
///         text typed so far: a returned text is submitted as the line, shown on the row as a submitted line is; null redraws
///         the row with the typed text intact.
///     </para>
///     <para>
///         With a key-availability check, the editor takes bracketed paste: after an Esc it reads ahead for the paste markers
///         <c>ESC [200~</c> (only while keys are available) and, inside a paste, <c>ESC [201~</c> (waiting for each key); keys
///         that do not complete a marker are replayed as typed. Inside a paste, <c>\r</c>, <c>\n</c> and <c>\r\n</c> each become one <c>\n</c>, a tab is kept,
///         every other control character is dropped, and the block is inserted at the cursor, with one redraw, when the end
///         marker arrives; Ctrl+C ends the paste and clears the line. The row shows a line break as <c>↵</c> and a tab as a
///         space. It shows a <c>_</c>, one per UTF-16 unit, for every other control character (one in an accepted suggestion,
///         for example), for U+2028 and U+2029, and for every Format character outside its joining context. A bidi control
///         such as U+202E is always a <c>_</c>, and so, whatever surrounds them, are these characters that can draw blank:
///         a lone surrogate, a private-use or unassigned code point and a Hangul filler letter. A ZWJ or ZWNJ shows only
///         between two characters that are not control, Format, space, separator or such blank characters (nor a line edge),
///         a Prepend sign only before such a character, and a tag character only inside an emoji tag sequence such as a
///         subdivision flag. A combining mark shows only after a base the row shows, with only shown marks and joiners
///         between; an invisible mark such as a variation selector shows only directly after the base or a visible mark, and
///         one at most per base. The submitted line keeps them all. No list is shown while the text holds a line break.
///         Suggestion rows show each item and description by the same rule, a line break as a space, and every Format
///         character the rule keeps as a <c>_</c>, so a mark the rule keeps after a joiner or a tag sequence then follows that
///         <c>_</c>; accepting a suggestion still inserts its item as it is.
///     </para>
/// </remarks>
public sealed class LineEditor
{
    /// <summary>The most suggestion rows shown at once; a longer list scrolls to keep the highlight visible.</summary>
    public const int MaxRows = 8;

    // The fewest input columns kept beside a long prompt.
    private const int _MinInputColumns = 8;

    private const string _Inverse = "\u001b[7m";
    private const string _Dim = "\u001b[2m";
    private const string _Reset = "\u001b[0m";
    private const string _ClearLineEnd = "\u001b[K";
    private const string _ClearScreenEnd = "\u001b[J";

    private const string _PasteStart = "[200~";

    private const string _PasteEnd = "[201~";

    // The back-tab sequence terminals send for Shift+Tab when it does not arrive as a Tab key with the Shift modifier.
    private const string _BackTab = "[Z";
    private readonly Func<string, string?>? _editor;
    private readonly IReadOnlyList<string> _history;
    private readonly Func<bool>? _keyAvailable;
    private readonly StringBuilder _paste = new();

    private readonly Func<ConsoleKeyInfo> _readKey;

    // Keys read ahead for a paste marker that did not complete it, read again before the key source.
    private readonly List<ConsoleKeyInfo> _replay = [];
    private readonly Func<string?>? _rotate;
    private readonly ISuggestionSource? _suggestions;
    private readonly Func<int> _width;
    private readonly Action<string> _write;
    private string? _dismissedToken;
    private string _draft = string.Empty;

    // The history entry shown, or _history.Count for the draft: the text typed before the first ↑ of this navigation.
    private int _historyIndex;

    // The token the highlight belongs to, and the token Esc hid the list for; "<start>:<token>".
    private string? _listToken;

    // Whether the last pasted key was a \r, so a \n right after it adds no second line break.
    private bool _pastedReturn;
    private bool _pasting;

    private string _prompt = string.Empty;
    private int _scroll;

    // The index of the first list item shown.

    /// <param name="readKey">Reads the next key without echoing it.</param>
    /// <param name="write">Writes output to the terminal.</param>
    /// <param name="width">The terminal width in columns, read at every redraw.</param>
    /// <param name="suggestions">The suggestion source; none shows no list.</param>
    /// <param name="keyAvailable">
    ///     Whether a key can be read without waiting; with none, an Esc reads nothing ahead and
    ///     bracketed paste is not recognized.
    /// </param>
    /// <param name="history">
    ///     The lines ↑ and ↓ recall, oldest first; read at each key, so the caller can add to it
    ///     between reads. None recalls nothing.
    /// </param>
    /// <param name="rotate">
    ///     What Shift+Tab does: returns the new prompt, which the row is redrawn with, or null to do
    ///     nothing. None makes Shift+Tab do nothing.
    /// </param>
    /// <param name="editor">
    ///     What Ctrl+G does: given the text typed so far, returns the text to submit as the line, or
    ///     null to go on editing the typed text. None makes Ctrl+G do nothing.
    /// </param>
    public LineEditor(Func<ConsoleKeyInfo> readKey, Action<string> write, Func<int> width, ISuggestionSource? suggestions = null,
        Func<bool>? keyAvailable = null, IReadOnlyList<string>? history = null, Func<string?>? rotate = null,
        Func<string, string?>? editor = null)
    {
        _readKey = readKey ?? throw new ArgumentNullException(nameof(readKey));
        _write = write ?? throw new ArgumentNullException(nameof(write));
        _width = width ?? throw new ArgumentNullException(nameof(width));
        _suggestions = suggestions;
        _keyAvailable = keyAvailable;
        _history = history ?? [];
        _rotate = rotate;
        _editor = editor;
    }

    /// <summary>The line as typed so far.</summary>
    private string Text { get; set; } = string.Empty;

    /// <summary>The cursor's index in <see cref="Text" />.</summary>
    private int Cursor { get; set; }

    /// <summary>The suggestion list on screen, or null when none is shown.</summary>
    private SuggestionList? List { get; set; }

    /// <summary>The index of the highlighted row of <see cref="List" />.</summary>
    private int Highlight { get; set; }

    /// <summary>The index of the first item of <see cref="List" /> shown; at most <see cref="MaxRows" /> rows show.</summary>
    private int Top { get; set; }

    /// <summary>
    ///     Reads one line after <paramref name="prompt" />, which is already on screen at the start of the cursor's row and is
    ///     redrawn with the input. Returns the line for <see cref="LineEditorOutcome.Submitted" />, otherwise null. Calls the
    ///     source's <see cref="ISuggestionSource.BeginPrompt" /> first; an exception from the source shows no list.
    /// </summary>
    public LineEditorResult ReadLine(string prompt)
    {
        _prompt = prompt ?? string.Empty;
        Text = string.Empty;
        Cursor = 0;
        _scroll = 0;
        List = null;
        _listToken = null;
        _dismissedToken = null;
        Highlight = 0;
        Top = 0;
        _replay.Clear();
        _pasting = false;
        _paste.Clear();
        _historyIndex = _history.Count;
        _draft = string.Empty;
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
            var key = Next();
            var c = key.KeyChar;
            var control = (key.Modifiers & ConsoleModifiers.Control) != 0;
            var escape = key.Key == ConsoleKey.Escape || c == '\u001b';

            if (_pasting)
            {
                if (ReadPasteKey(key, escape, control))
                {
                    continue;
                }
            }
            else if (escape && ReadMarker(_PasteStart, false))
            {
                _pasting = true;
                _pastedReturn = false;
                _paste.Clear();

                continue;
            }
            else if ((escape && ReadMarker(_BackTab, false))
                     || (key.Key == ConsoleKey.Tab && (key.Modifiers & ConsoleModifiers.Shift) != 0))
            {
                // Shift+Tab: the prompt changes; the text, cursor and list stay. A null from the hook changes nothing.
                if (_rotate?.Invoke() is not { } rotated)
                {
                    continue;
                }

                _prompt = rotated;
                Render();

                continue;
            }
            else if (c == '\a' || (control && key.Key == ConsoleKey.G))
            {
                if (_editor is null)
                {
                    continue;
                }

                // The row is cleared so the editor starts on a clean line; the message for an unsaved result lands there.
                _write("\r" + _ClearScreenEnd);
                var saved = _editor(Text);
                if (saved is null)
                {
                    Render();

                    continue;
                }

                Text = saved;
                Cursor = saved.Length;
                Finish("\r\n");

                return new LineEditorResult(LineEditorOutcome.Submitted, Text);
            }
            else if (key.Key == ConsoleKey.Enter || c is '\r' or '\n')
            {
                if (List is { } list && !TokenEquals(list, list.Items[Highlight].Item))
                {
                    Accept(list);
                }
                else
                {
                    Finish("\r\n");

                    return new LineEditorResult(LineEditorOutcome.Submitted, Text);
                }
            }
            else if (c == '\u0003' || (control && key.Key == ConsoleKey.C))
            {
                if (Text.Length == 0)
                {
                    Finish("\r\n");

                    return new LineEditorResult(LineEditorOutcome.Interrupted, null);
                }

                Clear();
            }
            else if (c == '\u0004' || (control && key.Key == ConsoleKey.D))
            {
                if (Text.Length == 0)
                {
                    Finish(string.Empty);

                    return new LineEditorResult(LineEditorOutcome.EndOfInput, null);
                }

                continue;
            }
            else if (key.Key == ConsoleKey.Tab || c == '\t')
            {
                if (List is not { } list)
                {
                    continue;
                }

                Accept(list);
            }
            else if (escape)
            {
                if (List is null)
                {
                    continue;
                }

                _dismissedToken = _listToken;
            }
            else if (key.Key == ConsoleKey.UpArrow || key.Key == ConsoleKey.DownArrow)
            {
                var step = key.Key == ConsoleKey.UpArrow ? -1 : 1;
                if (List is { } list)
                {
                    Highlight = (Highlight + step + list.Items.Count) % list.Items.Count;
                    ScrollToHighlight();
                    Render();

                    continue;
                }

                if (!Recall(step))
                {
                    continue;
                }

                UpdateList();

                // A recalled entry opens no list, so the next ↑/↓ goes on through history; the first edit brings it back.
                if (List is not null)
                {
                    _dismissedToken = _listToken;
                    List = null;
                }

                Render();

                continue;
            }
            else if (key.Key == ConsoleKey.LeftArrow)
            {
                Cursor -= ClusterLengthBefore(Cursor);
            }
            else if (key.Key == ConsoleKey.RightArrow)
            {
                Cursor += ClusterLengthAt(Cursor);
            }
            else if (key.Key == ConsoleKey.Home || c == '\u0001' || (control && key.Key == ConsoleKey.A))
            {
                Cursor = 0;
            }
            else if (key.Key == ConsoleKey.End || c == '\u0005' || (control && key.Key == ConsoleKey.E))
            {
                Cursor = Text.Length;
            }
            else if (key.Key == ConsoleKey.Backspace || c is '\b' or '\u007f')
            {
                if (Cursor == 0)
                {
                    continue;
                }

                var length = ClusterLengthBefore(Cursor);
                Text = Text.Remove(Cursor - length, length);
                Cursor -= length;
            }
            else if (key.Key == ConsoleKey.Delete)
            {
                if (Cursor == Text.Length)
                {
                    continue;
                }

                Text = Text.Remove(Cursor, ClusterLengthAt(Cursor));
            }
            else if (c != '\0' && !char.IsControl(c) && (key.Modifiers & ConsoleModifiers.Alt) == 0)
            {
                Text = Text.Insert(Cursor, c.ToString());
                Cursor++;
            }
            else
            {
                continue;
            }

            UpdateList();
            Render();
        }
    }

    /// <summary>The next key: one read ahead and not used first, then one from the key source.</summary>
    private ConsoleKeyInfo Next()
    {
        if (_replay.Count == 0)
        {
            return _readKey();
        }

        var key = _replay[0];
        _replay.RemoveAt(0);

        return key;
    }

    /// <summary>
    ///     After an Esc, reads ahead while the keys match <paramref name="marker" />: only while keys are available, or, with
    ///     <paramref name="wait" />, waiting for each one. True when they complete it; otherwise every key read ahead is put
    ///     back to be read next, in order.
    /// </summary>
    private bool ReadMarker(string marker, bool wait)
    {
        if (_keyAvailable is null)
        {
            return false;
        }

        var read = new List<ConsoleKeyInfo>();
        foreach (var expected in marker)
        {
            if (!wait && _replay.Count == 0 && !_keyAvailable())
            {
                break;
            }

            var next = Next();
            read.Add(next);

            if (next.KeyChar != expected)
            {
                break;
            }

            if (read.Count == marker.Length)
            {
                return true;
            }
        }

        _replay.InsertRange(0, read);

        return false;
    }

    /// <summary>
    ///     Handles one key inside a paste. Returns true while the paste goes on; false when it ended (the end marker inserted
    ///     the block, or Ctrl+C cleared the line), so the caller updates the list and redraws.
    /// </summary>
    private bool ReadPasteKey(ConsoleKeyInfo key, bool escape, bool control)
    {
        var c = key.KeyChar;
        var afterReturn = _pastedReturn;
        _pastedReturn = false;
        if (escape)
        {
            // An Esc that does not start the end marker is a control character, and dropped. The rest of the marker may
            // arrive in a later chunk of a large paste, so it is waited for.
            if (!ReadMarker(_PasteEnd, true))
            {
                return true;
            }

            var block = _paste.ToString();
            Text = Text.Insert(Cursor, block);
            Cursor += block.Length;
        }
        else if (c == '\u0003' || (control && key.Key == ConsoleKey.C))
        {
            // The way out when the end marker never arrives.
            Clear();
        }
        else
        {
            if (c == '\n')
            {
                if (!afterReturn)
                {
                    _paste.Append('\n');
                }
            }
            else if (c == '\r' || key.Key == ConsoleKey.Enter)
            {
                _paste.Append('\n');
                _pastedReturn = true;
            }
            else if (c == '\t' || (c != '\0' && !char.IsControl(c)))
            {
                _paste.Append(c);
            }

            return true;
        }

        _pasting = false;
        _paste.Clear();

        return false;
    }

    /// <summary>Clears the line (Ctrl+C) and leaves history navigation, so the next ↑ shows the newest entry.</summary>
    private void Clear()
    {
        Text = string.Empty;
        Cursor = 0;
        _dismissedToken = null;
        _historyIndex = _history.Count;
        _draft = string.Empty;
    }

    /// <summary>
    ///     Moves one history entry older (<paramref name="step" /> -1) or newer (1), the draft being the newest. Shows the
    ///     entry with the cursor at its end; the first move away from the draft saves it. False, with nothing changed,
    ///     at the oldest entry or the draft.
    /// </summary>
    private bool Recall(int step)
    {
        var index = _historyIndex + step;

        if (index < 0 || index > _history.Count)
        {
            return false;
        }

        if (_historyIndex == _history.Count)
        {
            _draft = Text;
        }

        _historyIndex = index;
        Text = index == _history.Count ? _draft : _history[index];
        Cursor = Text.Length;
        _dismissedToken = null;

        return true;
    }

    /// <summary>
    ///     The UTF-16 length from the last grapheme cluster boundary of the whole line before <paramref name="index" /> to
    ///     it; 0 at the start. The boundaries are the line's own, found by walking the line from its start.
    ///     <see cref="Scroll" /> walks the displayed line instead, whose clusters can differ (a placeholder splits a cluster
    ///     of the line: a private-use character and its mark show as two <c>_</c>); it already handles a cursor inside a
    ///     displayed cluster.
    /// </summary>
    private int ClusterLengthBefore(int index)
    {
        if (index <= 0)
        {
            return 0;
        }

        var start = 0;
        for (int next; (next = start + DisplayWidth.ClusterLength(Text.AsSpan(start))) < index; start = next)
        {
        }

        return index - start;
    }

    /// <summary>
    ///     The UTF-16 length from <paramref name="index" /> to the first grapheme cluster boundary of the whole line after
    ///     it; 0 at the end.
    /// </summary>
    private int ClusterLengthAt(int index)
    {
        if (index >= Text.Length)
        {
            return 0;
        }

        var end = 0;
        while (end <= index) end += DisplayWidth.ClusterLength(Text.AsSpan(end));

        return end - index;
    }

    private string Token(SuggestionList list)
    {
        return Text[list.Start..list.End];
    }

    private bool TokenEquals(SuggestionList list, string item)
    {
        return string.Equals(Token(list), item, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Replaces the token with the highlighted item (and a space, for commands and arguments).</summary>
    private void Accept(SuggestionList list)
    {
        var insert = list.Items[Highlight].Item + (list.AppendSpace ? " " : string.Empty);
        Text = Text[..list.Start] + insert + Text[list.End..];
        Cursor = list.Start + insert.Length;
        _dismissedToken = null;
    }

    /// <summary>Asks the source for the token at the cursor; keeps the highlight while the token stays the same.</summary>
    private void UpdateList()
    {
        List = null;
        if (Text.Contains('\n'))
        {
            // A multi-line prompt is not a command or a single word.
            _listToken = null;
            _dismissedToken = null;

            return;
        }

        SuggestionList? suggested;
        try
        {
            suggested = _suggestions?.Suggest(Text, Cursor);
        }
        catch (Exception)
        {
            // A failing source only means no list.
            suggested = null;
        }

        if (suggested is not { Items.Count: > 0 } list ||
            list.Start < 0 || list.End > Text.Length || list.Start > list.End)
        {
            _listToken = null;
            _dismissedToken = null;

            return;
        }

        var token = list.Start.ToString(CultureInfo.InvariantCulture) + ":" + Text[list.Start..list.End];

        if (token == _dismissedToken)
        {
            return;
        }

        _dismissedToken = null;
        if (token != _listToken)
        {
            _listToken = token;
            Highlight = 0;
            Top = 0;
        }

        List = list;
        Highlight = Math.Min(Highlight, list.Items.Count - 1);
        ScrollToHighlight();
    }

    /// <summary>Moves the visible window of rows so that it holds the highlighted item.</summary>
    private void ScrollToHighlight()
    {
        if (List is not { } list)
        {
            return;
        }

        if (Highlight < Top)
        {
            Top = Highlight;
        }

        if (Highlight >= Top + MaxRows)
        {
            Top = Highlight - MaxRows + 1;
        }

        Top = Math.Clamp(Top, 0, Math.Max(0, list.Items.Count - MaxRows));
    }

    /// <summary>Erases the list, leaves the input row as it is and writes <paramref name="end" />.</summary>
    private void Finish(string end)
    {
        List = null;
        Render();
        if (end.Length > 0)
        {
            _write(end);
        }
    }

    /// <summary>
    ///     Redraws the prompt row (scrolled so the cursor is visible), the list under it, and puts the cursor back. No row
    ///     takes more than <c>width - 1</c> columns; the cursor column is the width of the prompt plus the input shown
    ///     before the cursor.
    /// </summary>
    private void Render()
    {
        var width = Math.Max(2, _width());
        var prompt = _prompt;
        var maxPrompt = Math.Max(0, width - 1 - _MinInputColumns);
        if (DisplayWidth.Of(prompt) > maxPrompt)
        {
            prompt = prompt[..DisplayWidth.PrefixLength(prompt, maxPrompt)];
        }

        var promptColumns = DisplayWidth.Of(prompt);
        var columns = Math.Max(1, width - 1 - promptColumns);

        var text = Displayed(Text);
        Scroll(text, columns);
        var rest = text.AsSpan(_scroll);
        var shown = DisplayWidth.PrefixLength(rest, columns);
        var visible = rest[..shown].ToString();

        var output = new StringBuilder();
        output.Append('\r').Append(prompt).Append(visible).Append(_ClearLineEnd);
        var rows = 0;
        if (List is { } list)
        {
            var items = list.Items.Skip(Top).Take(MaxRows).ToArray();
            var itemWidth = items.Max(s => DisplayWidth.Of(SuggestionText(s.Item)));
            for (var i = Top; i < Top + items.Length; i++)
            {
                output.Append("\r\n").Append(Row(list.Items[i], itemWidth, width - 1, i == Highlight)).Append(_ClearLineEnd);
                rows++;
            }
        }

        output.Append(_ClearScreenEnd);
        if (rows > 0)
        {
            output.Append("\u001b[").Append(rows).Append('A');
        }

        output.Append('\r');

        // The input shown before the cursor; the cursor is past the shown part only when not even its own cluster fits.
        var column = promptColumns + DisplayWidth.Of(rest[..Math.Clamp(Cursor - _scroll, 0, shown)]);
        if (column > 0)
        {
            output.Append("\u001b[").Append(column).Append('C');
        }

        _write(output.ToString());
    }

    /// <summary>
    ///     The line as the row shows it: a line break as <c>↵</c>, a tab as a space, and as one <c>_</c> per UTF-16 unit
    ///     every other Control character (an ESC from an accepted suggestion, for example), U+2028, U+2029, every Format
    ///     character outside its joining context and every <see cref="Blank" /> character (<see cref="Hidden" />; a bidi
    ///     control, for example), so the terminal gets none of them. A whole emoji tag sequence
    ///     (<see cref="TagSequenceLength" />) shows as it is. A combining mark shows only when the row shows a base before
    ///     it (a character that is not a mark nor Format) with only shown marks and shown joiners between; an
    ///     <see cref="InvisibleMark" /> shows only directly after a shown base or visible mark, and only one per base. Every
    ///     other mark is a <c>_</c> too. The result has the line's length, so indices into the line are indices into this.
    ///     A line break is not a base. <paramref name="lineBreak" /> is what a <c>\n</c> shows as.
    /// </summary>
    private static string Displayed(string text, char lineBreak = '↵')
    {
        var builder = new StringBuilder(text.Length);

        // Whether the row shows a base before i with only shown marks and joiners after it, whether the last
        // character it shows is a base or a visible mark, and whether it shows an invisible mark on that base.
        bool based = false, direct = false, selected = false;
        for (var i = 0; i < text.Length;)
        {
            var sequence = TagSequenceLength(text, i);
            var length = sequence > 0 ? sequence : char.IsSurrogatePair(text, i) ? 2 : 1;
            var c = text[i];
            var category = CharUnicodeInfo.GetUnicodeCategory(text, i);
            var mark = category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark;

            var invisible = mark && InvisibleMark(ScalarAt(text, i));
            var shown = c is not ('\n' or '\t')
                        && (sequence > 0 || (!Hidden(text, i) && (!mark || (invisible ? direct && !selected : based))));

            if (c == '\n')
            {
                builder.Append(lineBreak);
            }
            else if (c == '\t')
            {
                builder.Append(' ');
            }
            else if (shown)
            {
                builder.Append(text, i, length);
            }
            else
            {
                builder.Append('_', length);
            }

            // A tag sequence starts with U+1F3F4, a symbol, so it is a base.
            if (!shown)
            {
                based = direct = false;
            }
            else if (category == UnicodeCategory.Format)
            {
                (based, direct) = (based && c is '\u200C' or '\u200D', false);
            }
            else if (mark)
            {
                (direct, selected) = (!invisible, selected || invisible);
            }
            else
            {
                (based, direct, selected) = (true, true, false);
            }

            i += length;
        }

        return builder.ToString();
    }

    /// <summary>
    ///     Whether <paramref name="scalar" /> is a combining mark that draws nothing: the combining grapheme joiner, the
    ///     Khmer inherent vowels, the Mongolian free variation selectors and the variation selectors.
    /// </summary>
    private static bool InvisibleMark(int scalar)
    {
        return scalar is 0x034F or 0x17B4 or 0x17B5 or >= 0x180B and <= 0x180D or 0x180F or >= 0xFE00 and <= 0xFE0F
            or >= 0xE0100 and <= 0xE01EF;
    }

    /// <summary>
    ///     Whether the row shows the character at <paramref name="index" /> as placeholders: a Control character (the
    ///     caller handles <c>\n</c> and tab), U+2028, U+2029, a <see cref="Blank" /> character, and a Format character
    ///     outside its joining context. ZWNJ and ZWJ show only between two <see cref="Joinable" /> characters, a Prepend
    ///     number sign only before one, and the emoji tag characters only inside a whole tag sequence, which the caller
    ///     copies before asking; every other Format character (a bidi control, for example) is hidden. Marks are the
    ///     caller's (<see cref="Displayed" />). These candidates are the Format (Cf) characters with
    ///     Grapheme_Cluster_Break Extend, ZWJ or Prepend in Unicode 16 (UAX #29 GraphemeBreakProperty).
    /// </summary>
    private static bool Hidden(string text, int index)
    {
        var category = CharUnicodeInfo.GetUnicodeCategory(text, index);

        if (category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
        {
            return true;
        }

        if (Blank(text, index))
        {
            return true;
        }

        if (category != UnicodeCategory.Format)
        {
            return false;
        }

        var after = index + (char.IsSurrogatePair(text, index) ? 2 : 1);
        var before = index >= 2 && char.IsSurrogatePair(text[index - 2], text[index - 1]) ? index - 2 : index - 1;

        return char.ConvertToUtf32(text, index) switch
        {
            0x200C or 0x200D => !Joinable(text, before) || !Joinable(text, after),
            >= 0x0600 and <= 0x0605 or 0x06DD or 0x070F or 0x0890 or 0x0891 or 0x08E2 or 0x110BD or 0x110CD => !Joinable(text, after),
            _ => true
        };
    }

    /// <summary>
    ///     Whether the scalar at <paramref name="index" /> is one a joiner or a Prepend sign can join: any but a Control,
    ///     Format, space or line or paragraph separator character or a <see cref="Blank" /> one. The line's start and end
    ///     are not.
    /// </summary>
    private static bool Joinable(string text, int index)
    {
        return index >= 0 && index < text.Length && !Blank(text, index) && CharUnicodeInfo.GetUnicodeCategory(text, index) is not (
            UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
    }

    /// <summary>
    ///     Whether the row always shows the character at <paramref name="index" /> as placeholders, whatever surrounds it:
    ///     a lone surrogate, a private-use or unassigned code point (a noncharacter included), and the Hangul filler
    ///     letters U+115F, U+1160, U+3164 and U+FFA0. Unassigned means in the runtime's Unicode data
    ///     (<see cref="CharUnicodeInfo" />), so a character from a later Unicode version is one too.
    /// </summary>
    private static bool Blank(string text, int index)
    {
        return CharUnicodeInfo.GetUnicodeCategory(text, index) is UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
                   or UnicodeCategory.OtherNotAssigned
               || text[index] is '\u115F' or '\u1160' or '\u3164' or '\uFFA0';
    }

    /// <summary>
    ///     The UTF-16 length of the emoji tag sequence at <paramref name="index" /> (U+1F3F4, one or more tag characters
    ///     U+E0020–U+E007E, then the cancel tag U+E007F, as in a subdivision flag), or 0 when none starts there.
    /// </summary>
    private static int TagSequenceLength(string text, int index)
    {
        if (ScalarAt(text, index) != 0x1F3F4)
        {
            return 0;
        }

        var end = index + 2;
        while (ScalarAt(text, end) is >= 0xE0020 and <= 0xE007E) end += 2;

        return end > index + 2 && ScalarAt(text, end) == 0xE007F ? end + 2 - index : 0;
    }

    /// <summary>The scalar value at <paramref name="index" />, or -1 past the end or at a lone surrogate.</summary>
    private static int ScalarAt(string text, int index)
    {
        return index < text.Length && Rune.TryGetRuneAt(text, index, out var rune) ? rune.Value : -1;
    }

    /// <summary>
    ///     Moves <see cref="_scroll" />, the text index where the visible input starts, so that the cursor is within
    ///     <paramref name="columns" /> columns of it. It always lands on a grapheme cluster boundary of
    ///     <paramref name="text" />, the displayed line, and never leaves columns empty that text before it could fill.
    /// </summary>
    private void Scroll(string text, int columns)
    {
        // The start of every cluster, then the end of the text.
        var bounds = new List<int>();
        for (var i = 0; i < text.Length; i += DisplayWidth.ClusterLength(text.AsSpan(i)))
        {
            bounds.Add(i);
        }

        bounds.Add(text.Length);
        var last = bounds.Count - 1;

        // The cluster that starts at or holds an index: an edit that joins the characters around the cursor (typing, or
        // deleting what separated them) can leave it inside one.
        int ClusterOf(int index)
        {
            var found = bounds.BinarySearch(Math.Clamp(index, 0, text.Length));

            return found >= 0 ? found : ~found - 1;
        }

        int Columns(int cluster)
        {
            return DisplayWidth.Of(text.AsSpan(bounds[cluster], bounds[cluster + 1] - bounds[cluster]));
        }

        var start = ClusterOf(_scroll);

        // Not after the first boundary from which the rest of the text fits, so a shortened line refills the row.
        var fits = last;
        for (var used = 0; fits > 0 && (used += Columns(fits - 1)) <= columns; fits--)
        {
        }

        start = Math.Min(start, fits);

        var cursor = ClusterOf(Cursor);
        if (cursor < start)
        {
            start = cursor;
        }

        // Forward, a cluster at a time, until the text up to the cursor fits; a cluster holding the cursor counts whole.
        var end = Cursor > bounds[cursor] ? bounds[cursor + 1] : Cursor;
        var before = DisplayWidth.Of(text.AsSpan(bounds[start], end - bounds[start]));
        while (before > columns && start < cursor)
        {
            before -= Columns(start);
            start++;
        }

        _scroll = bounds[start];
    }

    /// <summary>
    ///     A suggestion item or description as its row shows it: the editor row's rule (<see cref="Displayed" />) with every
    ///     line ending (<see cref="string.ReplaceLineEndings(string)" />: CR, LF, CRLF, FF, NEL, LS, PS) shown as one space,
    ///     then <see cref="DisplayText.Safe" />, which turns each Format character the rule keeps (a joiner in context, a
    ///     Prepend sign, an emoji tag sequence) into one <c>_</c> per scalar; a mark the rule keeps after such a joiner or
    ///     tag sequence then follows that <c>_</c>. <see cref="ToolActivityRenderer.Fit" /> runs
    ///     <see cref="DisplayText.Safe" /> again and changes nothing, so the row is measured on the text it draws.
    /// </summary>
    private static string SuggestionText(string text)
    {
        return DisplayText.Safe(Displayed(text.ReplaceLineEndings("\n"), ' '));
    }

    /// <summary>
    ///     <c>&lt;item&gt;  &lt;description&gt;</c>, each field made safe on its own (<see cref="SuggestionText" />), the
    ///     item padded to <paramref name="itemWidth" /> columns and the row cut to <paramref name="width" /> columns; inverse
    ///     when highlighted.
    /// </summary>
    private static string Row(Suggestion suggestion, int itemWidth, int width, bool highlighted)
    {
        var item = SuggestionText(suggestion.Item);
        var description = SuggestionText(suggestion.Description);
        var line = description.Length == 0
            ? item
            : item + new string(' ', Math.Max(0, itemWidth - DisplayWidth.Of(item))) + "  " + description;

        line = ToolActivityRenderer.Fit(line, width);

        if (highlighted)
        {
            return _Inverse + line + _Reset;
        }

        var split = Math.Min(item.Length, line.Length);

        return split == line.Length ? line : line[..split] + _Dim + line[split..] + _Reset;
    }
}
