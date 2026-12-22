using System.Globalization;
using System.Text;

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

/// <summary>
///     What <see cref="LineEditor.ReadLine" /> read: how it ended, and the line when it was submitted. A preempted read
///     carries the draft instead, its text in <see cref="Line" /> and its cursor in <see cref="Cursor" />.
/// </summary>
public readonly record struct LineEditorResult(LineEditorOutcome Outcome, string? Line)
{
    /// <summary>The cursor's index in a preempted read's draft; 0 otherwise.</summary>
    public int Cursor { get; init; }
}

/// <summary>
///     A multiline editor for an interactive terminal, with a live suggestion list under the input. It reads keys from
///     a key source and writes ANSI output through a writer, so it runs without a console.
/// </summary>
/// <remarks>
///     Printable characters insert at the cursor (not with Alt), one UTF-16 code unit per key; Backspace, Delete, ←/→,
///     Home/End and Ctrl+A/Ctrl+E edit, Backspace (also Ctrl+H, which sends <c>\b</c>), Delete, ← and → stepping over a whole
///     grapheme cluster of the line (a letter with its marks, an emoji sequence); Shift+Enter or Ctrl+J inserts a newline; Enter submits;
///     Ctrl+D on an empty line ends input and on a typed one deletes at the cursor; Ctrl+C clears a typed line and, on an
///     empty one, interrupts. The readline keys edit over the same clusters, the line being the whole input: Ctrl+T swaps
///     the cluster before the cursor with the one at it and moves past both (at the end, the two before it), Ctrl+K and
///     Ctrl+U delete to the end and to the start of the line, Ctrl+W deletes the word before the cursor (a run of
///     non-whitespace), and the Alt word keys use letter-or-digit words, anything else separating: Alt+B, Alt+← and Ctrl+←
///     move to the start of the word before the cursor, Alt+F, Alt+→ and Ctrl+→ to the end of the word after it,
///     Alt+Backspace deletes the word before, and Alt+D, Alt+Delete and Ctrl+Delete the word after. An Alt key also
///     arrives as Esc and then its key (<c>b</c>, <c>f</c>, <c>d</c>, either case, DEL, <c>\b</c>, ←, → or Delete), read
///     ahead only while keys are available; any other key, or none ready, leaves the Esc an Esc and the key read next. Input wider than
///     the terminal scrolls horizontally on the active row, and tall drafts scroll vertically. The row, the cursor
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
///         marker arrives; Ctrl+C ends the paste and clears the line. Each line starts on its own row, aligned with the
///         first line. A tab displays as a space. The editor shows a <c>_</c> per UTF-16 unit for other controls (in a suggestion,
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
public sealed partial class LineEditor
{
    /// <summary>The most suggestion rows shown at once; a longer list scrolls to keep the highlight visible.</summary>
    public const int MaxRows = 8;

    // The fewest input columns kept beside a long prompt.
    private const int _MinInputColumns = 8;

    // How often a preemptible read looks for a key or for its preemption while it waits.
    private static readonly TimeSpan _PreemptPoll = TimeSpan.FromMilliseconds(20);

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
    private readonly Func<int>? _height;
    private readonly Func<string, string>? _stylePrompt;
    private readonly Func<string, string, string>? _styleSubmitted;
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
    private int _firstLine;
    // Physical offset from the top of the last redraw, even when the next edit removes line breaks.
    private int _cursorRow;
    private bool _escapeCancels;
    private bool _tabRotates;
    private bool _clearOnSubmit;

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
    /// <param name="stylePrompt">
    ///     Optional ANSI styler applied to the prompt string only when writing to the terminal, after column width has been
    ///     measured on the plain prompt text.
    /// </param>
    /// <param name="styleSubmitted">
    ///     Optional ANSI styler applied to a non-blank submitted line (<c>(prompt, displayedText)</c>) on Enter or Ctrl+G so
    ///     the user's command stands out in scrollback; must reset attributes before returning.
    /// </param>
    /// <param name="height">Available rows for a multiline draft; defaults to 24.</param>
    public LineEditor(
        Func<ConsoleKeyInfo> readKey,
        Action<string> write,
        Func<int> width,
        ISuggestionSource? suggestions = null,
        Func<bool>? keyAvailable = null,
        IReadOnlyList<string>? history = null,
        Func<string?>? rotate = null,
        Func<string, string?>? editor = null,
        Func<string, string>? stylePrompt = null,
        Func<string, string, string>? styleSubmitted = null,
        Func<int>? height = null)
    {
        _height = height;
        _readKey = readKey ?? throw new ArgumentNullException(nameof(readKey));
        _write = write ?? throw new ArgumentNullException(nameof(write));
        _width = width ?? throw new ArgumentNullException(nameof(width));
        _suggestions = suggestions;
        _keyAvailable = keyAvailable;
        _history = history ?? [];
        _rotate = rotate;
        _editor = editor;
        _stylePrompt = stylePrompt;
        _styleSubmitted = styleSubmitted;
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
    ///     <para>
    ///         The read starts with <paramref name="initialText" /> typed and the cursor at <paramref name="initialCursor" />
    ///         (clamped to the text), shown at once. With <paramref name="preempt" /> and a key-availability check, while no
    ///         key is ready (and no paste is in progress) the editor asks <paramref name="preempt" /> every 20 ms: true ends
    ///         the read as <see cref="LineEditorOutcome.Preempted" />, with the prompt row and the list under it cleared, the
    ///         cursor at the row's start, and the draft and its cursor in the result.
    ///     </para>
    /// </summary>
    public LineEditorResult ReadLine(
        string prompt,
        string initialText = "",
        int initialCursor = 0,
        Func<bool>? preempt = null,
        bool escapeCancels = false,
        bool tabRotates = false,
        bool clearOnSubmit = false)
    {
        _escapeCancels = escapeCancels;
        _tabRotates = tabRotates;
        _clearOnSubmit = clearOnSubmit;
        Reset(prompt, initialText ?? string.Empty, initialCursor);
        BeginSuggestions();
        if (Text.Length > 0)
        {
            Render();
        }

        while (true)
        {
            if (preempt is not null && WaitForKeyOrPreemption(preempt))
            {
                ClearInput();

                return new LineEditorResult(LineEditorOutcome.Preempted, Text) { Cursor = Cursor };
            }

            switch (HandleKey(Next()))
            {
                case KeyEffect.Edited:
                    UpdateList();
                    Render();

                    break;
                case KeyEffect.Submitted:
                    return new LineEditorResult(LineEditorOutcome.Submitted, Text);
                case KeyEffect.Interrupted:
                    return new LineEditorResult(LineEditorOutcome.Interrupted, null);
                case KeyEffect.EndOfInput:
                    return new LineEditorResult(LineEditorOutcome.EndOfInput, null);
                case KeyEffect.Canceled:
                    return new LineEditorResult(LineEditorOutcome.Canceled, null);
            }
        }
    }

    /// <summary>
    ///     Waits, polling, until a key is ready (false) or <paramref name="preempt" /> says the read must end (true). Keys read
    ///     ahead, a paste in progress and an editor without a key-availability check never wait here.
    /// </summary>
    private bool WaitForKeyOrPreemption(Func<bool> preempt)
    {
        if (_keyAvailable is null || _replay.Count > 0 || _pasting)
        {
            return false;
        }

        while (!_keyAvailable())
        {
            if (preempt())
            {
                return true;
            }

            Thread.Sleep(_PreemptPoll);
        }

        return false;
    }

    /// <summary>
    ///     Starts a read: <paramref name="text" /> after <paramref name="prompt" /> with the cursor at
    ///     <paramref name="cursor" />, no list, no paste and no history navigation.
    /// </summary>
    private void Reset(string prompt, string text, int cursor)
    {
        _prompt = prompt;
        Text = text;
        Cursor = Math.Clamp(cursor, 0, text.Length);
        _scroll = 0;
        _firstLine = 0;
        _cursorRow = 0;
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
    }

    /// <summary>Tells the suggestion source a prompt is read.</summary>
    private void BeginSuggestions()
    {
        try
        {
            _suggestions?.BeginPrompt();
        }
        catch (Exception)
        {
            // A failing source only means no suggestions.
        }
    }

    /// <summary>
    ///     Handles one key: inside a paste, the paste's; after an Esc, a paste start, a back-tab sequence or an Alt key
    ///     (<see cref="ReadAltKey" />); else Shift+Tab, then the editing keys (<see cref="HandleEditingKey" />).
    /// </summary>
    private KeyEffect HandleKey(ConsoleKeyInfo key)
    {
        var escape = key.Key == ConsoleKey.Escape || key.KeyChar == '\u001b';

        if (_pasting)
        {
            return ReadPasteKey(key, escape) ? KeyEffect.Handled : KeyEffect.Edited;
        }

        if (escape && ReadMarker(_PasteStart, wait: false))
        {
            StartPaste();

            return KeyEffect.Handled;
        }

        if ((escape && ReadMarker(_BackTab, wait: false)) || IsShiftTab(key))
        {
            return RotatePrompt();
        }

        // CSI-u and xterm modifyOtherKeys encode Shift+Enter as a sequence instead of a modified key.
        if (escape && (ReadMarker("[13;2u", wait: false) || ReadMarker("[27;2;13~", wait: false)))
        {
            return InsertTyped('\n');
        }

        if (escape && ReadAltKey() is { } alt)
        {
            return HandleEditingKey(alt, escape: false);
        }

        return HandleEditingKey(key, escape);
    }

    /// <summary>Dispatches every key outside a paste other than Shift+Tab, in the order the keys are told apart.</summary>
    private KeyEffect HandleEditingKey(ConsoleKeyInfo key, bool escape)
    {
        return key switch
        {
            _ when IsControlKey(key, '\a', ConsoleKey.G) => OpenEditor(),
            { Key: ConsoleKey.Enter } or { KeyChar: '\r' or '\n' } when (key.Modifiers & ConsoleModifiers.Shift) != 0 => InsertTyped('\n'),
            _ when IsControlKey(key, '\n', ConsoleKey.J) => InsertTyped('\n'),
            { Key: ConsoleKey.Enter } or { KeyChar: '\r' } => Enter(),
            _ when IsControlKey(key, '\u0003', ConsoleKey.C) => Interrupt(),
            _ when IsControlKey(key, '\u0004', ConsoleKey.D) => EndInput(),
            { Key: ConsoleKey.Tab } or { KeyChar: '\t' } => AcceptHighlighted(),
            _ when escape => HideList(),
            { Key: ConsoleKey.UpArrow } => MoveVertically(-1),
            { Key: ConsoleKey.DownArrow } => MoveVertically(1),
            { Key: ConsoleKey.LeftArrow } when IsWordKey(key) => MoveWordBackward(),
            _ when IsAltKey(key, ConsoleKey.B) => MoveWordBackward(),
            { Key: ConsoleKey.RightArrow } when IsWordKey(key) => MoveWordForward(),
            _ when IsAltKey(key, ConsoleKey.F) => MoveWordForward(),
            { Key: ConsoleKey.LeftArrow } => MoveCursor(Cursor - ClusterLengthBefore(Cursor)),
            { Key: ConsoleKey.RightArrow } => MoveCursor(Cursor + ClusterLengthAt(Cursor)),
            { Key: ConsoleKey.Home } => MoveCursor(0),
            _ when IsControlKey(key, '\u0001', ConsoleKey.A) => MoveCursor(0),
            { Key: ConsoleKey.End } => MoveCursor(Text.Length),
            _ when IsControlKey(key, '\u0005', ConsoleKey.E) => MoveCursor(Text.Length),
            _ when IsControlKey(key, '\u0014', ConsoleKey.T) => Transpose(),
            _ when IsControlKey(key, '\v', ConsoleKey.K) => KillToEnd(),
            _ when IsControlKey(key, '\u0015', ConsoleKey.U) => KillToStart(),
            _ when IsControlKey(key, '\u0017', ConsoleKey.W) => DeleteWordBackward(shellWord: true),
            _ when IsAltKey(key, ConsoleKey.Backspace) => DeleteWordBackward(shellWord: false),
            { Key: ConsoleKey.Backspace } or { KeyChar: '\b' or '\u007f' } => DeleteBackward(),
            _ when IsAltKey(key, ConsoleKey.D) => DeleteWordForward(),
            { Key: ConsoleKey.Delete } when IsWordKey(key) => DeleteWordForward(),
            { Key: ConsoleKey.Delete } => DeleteForward(),
            _ when IsTyped(key) => InsertTyped(key.KeyChar),
            _ => KeyEffect.Handled
        };
    }

    /// <summary>
    ///     Whether <paramref name="key" /> is the control character <paramref name="character" /> or Ctrl with
    ///     <paramref name="letter" /> (not AltGr typing a character on it).
    /// </summary>
    private static bool IsControlKey(ConsoleKeyInfo key, char character, ConsoleKey letter)
    {
        return key.KeyChar == character ||
               ((key.Modifiers & ConsoleModifiers.Control) != 0 && key.Key == letter && !IsAltGr(key));
    }

    /// <summary>
    ///     Whether <paramref name="key" /> is AltGr typing a character: Windows reports AltGr as Ctrl+Alt, with the character
    ///     it produces (<c>|</c> on W, <c>{</c> on B in a Croatian layout).
    /// </summary>
    private static bool IsAltGr(ConsoleKeyInfo key)
    {
        const ConsoleModifiers altGr = ConsoleModifiers.Control | ConsoleModifiers.Alt;

        return (key.Modifiers & altGr) == altGr && key.KeyChar != '\0' && !char.IsControl(key.KeyChar);
    }

    /// <summary>Whether <paramref name="key" /> is a Tab key with the Shift modifier.</summary>
    private static bool IsShiftTab(ConsoleKeyInfo key)
    {
        return key.Key == ConsoleKey.Tab && (key.Modifiers & ConsoleModifiers.Shift) != 0;
    }

    /// <summary>Whether <paramref name="key" /> types its character: a printable one, not with Alt.</summary>
    private static bool IsTyped(ConsoleKeyInfo key)
    {
        var c = key.KeyChar;

        return c != '\0' && !char.IsControl(c) && (key.Modifiers & ConsoleModifiers.Alt) == 0;
    }

    /// <summary>After the paste start marker: collects the pasted keys until the end marker.</summary>
    private void StartPaste()
    {
        _pasting = true;
        _pastedReturn = false;
        _paste.Clear();
    }

    /// <summary>Shift+Tab: the prompt changes; the text, cursor and list stay. A null from the hook changes nothing.</summary>
    private KeyEffect RotatePrompt()
    {
        if (_rotate?.Invoke() is not { } rotated)
        {
            return KeyEffect.Handled;
        }

        _prompt = rotated;
        Render();

        return KeyEffect.Handled;
    }

    /// <summary>Ctrl+G: hands the typed text to the editor hook, and submits the text it returns.</summary>
    private KeyEffect OpenEditor()
    {
        if (_editor is null)
        {
            return KeyEffect.Handled;
        }

        // The row is cleared so the editor starts on a clean line; the message for an unsaved result lands there.
        ClearInput();
        var saved = _editor(Text);
        if (saved is null)
        {
            Render();

            return KeyEffect.Handled;
        }

        Text = saved;
        Cursor = saved.Length;
        FinishSubmitted();

        return KeyEffect.Submitted;
    }

    /// <summary>Enter: accepts the highlighted item unless the token already equals it; otherwise submits the line.</summary>
    private KeyEffect Enter()
    {
        if (List is { } list && !TokenEquals(list, list.Items[Highlight].Item))
        {
            Accept(list);

            return KeyEffect.Edited;
        }

        if (_clearOnSubmit)
        {
            ClearInput();
        }
        else
        {
            FinishSubmitted();
        }

        return KeyEffect.Submitted;
    }

    /// <summary>Ctrl+C: clears a typed line; on an empty one, interrupts.</summary>
    private KeyEffect Interrupt()
    {
        if (Text.Length == 0)
        {
            if (_escapeCancels)
            {
                ClearInput();

                return KeyEffect.Canceled;
            }

            Finish("\r\n");

            return KeyEffect.Interrupted;
        }

        Clear();

        return KeyEffect.Edited;
    }

    /// <summary>Ctrl+D: ends input on an empty line; on a typed one, deletes the grapheme cluster at the cursor.</summary>
    private KeyEffect EndInput()
    {
        if (Text.Length > 0)
        {
            return DeleteForward();
        }

        if (_escapeCancels)
        {
            ClearInput();

            return KeyEffect.Canceled;
        }

        Finish(string.Empty);

        return KeyEffect.EndOfInput;
    }

    /// <summary>Tab: accepts the highlighted item of the list shown, or rotates the prompt when <see cref="_tabRotates" /> is set.</summary>
    private KeyEffect AcceptHighlighted()
    {
        if (List is not { } list)
        {
            return _tabRotates ? RotatePrompt() : KeyEffect.Handled;
        }

        Accept(list);

        return KeyEffect.Edited;
    }

    /// <summary>Esc: hides the list until the token changes, or cancels the read when <see cref="_escapeCancels" /> is set.</summary>
    private KeyEffect HideList()
    {
        if (List is null)
        {
            if (_escapeCancels)
            {
                ClearInput();

                return KeyEffect.Canceled;
            }

            return KeyEffect.Handled;
        }

        _dismissedToken = _listToken;

        return KeyEffect.Edited;
    }

    /// <summary>↑ (<paramref name="step" /> -1) or ↓ (1): moves the highlight of the list shown, or else through history.</summary>
    private KeyEffect MoveVertically(int step)
    {
        if (List is { } list)
        {
            Highlight = (Highlight + step + list.Items.Count) % list.Items.Count;
            ScrollToHighlight();
            Render();

            return KeyEffect.Handled;
        }

        if (!Recall(step))
        {
            return KeyEffect.Handled;
        }

        UpdateList();

        // A recalled entry opens no list, so the next ↑/↓ goes on through history; the first edit brings it back.
        if (List is not null)
        {
            _dismissedToken = _listToken;
            List = null;
        }

        Render();

        return KeyEffect.Handled;
    }

    private KeyEffect MoveCursor(int cursor)
    {
        Cursor = cursor;

        return KeyEffect.Edited;
    }

    /// <summary>Backspace: deletes the grapheme cluster before the cursor.</summary>
    private KeyEffect DeleteBackward()
    {
        if (Cursor == 0)
        {
            return KeyEffect.Handled;
        }

        var length = ClusterLengthBefore(Cursor);
        Text = Text.Remove(Cursor - length, length);
        Cursor -= length;

        return KeyEffect.Edited;
    }

    /// <summary>Delete: deletes the grapheme cluster at the cursor.</summary>
    private KeyEffect DeleteForward()
    {
        if (Cursor == Text.Length)
        {
            return KeyEffect.Handled;
        }

        Text = Text.Remove(Cursor, ClusterLengthAt(Cursor));

        return KeyEffect.Edited;
    }

    /// <summary>Inserts a typed character at the cursor.</summary>
    private KeyEffect InsertTyped(char c)
    {
        Text = Text.Insert(Cursor, c.ToString());
        Cursor++;

        return KeyEffect.Edited;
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
    private bool ReadPasteKey(ConsoleKeyInfo key, bool escape)
    {
        var afterReturn = _pastedReturn;
        _pastedReturn = false;
        if (escape)
        {
            // An Esc that does not start the end marker is a control character, and dropped. The rest of the marker may
            // arrive in a later chunk of a large paste, so it is waited for.
            if (!ReadMarker(_PasteEnd, wait: true))
            {
                return true;
            }

            var block = _paste.ToString();
            Text = Text.Insert(Cursor, block);
            Cursor += block.Length;
        }
        else if (IsControlKey(key, '\u0003', ConsoleKey.C))
        {
            // The way out when the end marker never arrives.
            Clear();
        }
        else
        {
            AppendPasted(key, afterReturn);

            return true;
        }

        _pasting = false;
        _paste.Clear();

        return false;
    }

    /// <summary>
    ///     Adds one pasted key to the block: <c>\r</c>, <c>\n</c> and <c>\r\n</c> (<paramref name="afterReturn" />: the
    ///     key before was a <c>\r</c>) each one <c>\n</c>, a tab or a printable character as it is; any other control
    ///     character is dropped.
    /// </summary>
    private void AppendPasted(ConsoleKeyInfo key, bool afterReturn)
    {
        var c = key.KeyChar;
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
        while (end <= index)
        {
            end += DisplayWidth.ClusterLength(Text.AsSpan(end));
        }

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

    private string InputOrigin => _cursorRow == 0 ? "\r" : $"\u001b[{_cursorRow}A\r";

    private void ClearInput()
    {
        _write(InputOrigin + _ClearScreenEnd);
        _cursorRow = 0;
    }

    // Keep the original text and cursor indices intact, including CRLF in history or external editor input.
    private string[] InputLines() => Text.Replace("\r\n", "\n").Split('\n');

    /// <summary>Write the whole submitted block, even if the cursor was above its last row or the draft scrolled.</summary>
    private void FinishSubmitted()
    {
        var style = string.IsNullOrWhiteSpace(Text) ? null : _styleSubmitted;
        if (style is null && !Text.Contains('\n'))
        {
            Finish("\r\n");

            return;
        }

        List = null;
        var output = new StringBuilder(InputOrigin).Append(_ClearScreenEnd);
        var indent = new string(' ', DisplayWidth.Of(_prompt));
        var lines = InputLines();
        for (var i = 0; i < lines.Length; i++)
        {
            var prefix = i == 0 ? _prompt : indent;
            var text = Displayed(lines[i]);
            if (style is not null)
            {
                output.Append(style(prefix, text));
            }
            else
            {
                output.Append(i == 0 && _stylePrompt is not null ? _stylePrompt(prefix) : prefix).Append(text);
            }

            output.Append("\r\n");
        }

        _write(output.ToString());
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

        var lines = InputLines();
        var before = Text.AsSpan(0, Cursor);
        var active = before.Count('\n');
        var cursor = Math.Min(before.Length - before.LastIndexOf('\n') - 1, lines[active].Length);
        var height = lines.Length == 1 ? 1 : Math.Max(1, _height?.Invoke() ?? 24);
        var count = Math.Min(height, lines.Length);
        var output = new StringBuilder(InputOrigin);
        if (active != _firstLine + _cursorRow)
        {
            _scroll = 0;
        }

        // A tall paste must not scroll the top of the redraw out of the terminal's addressable area.
        _firstLine = Math.Clamp(_firstLine, Math.Max(0, active - count + 1), Math.Min(active, lines.Length - count));
        _cursorRow = active - _firstLine;
        var indent = count > 1 ? new string(' ', promptColumns) : string.Empty;
        var column = promptColumns;
        for (var row = 0; row < count; row++)
        {
            if (row == 0)
            {
                output.Append(_stylePrompt?.Invoke(prompt) ?? prompt);
            }
            else
            {
                output.Append("\r\n").Append(indent);
            }

            var text = Displayed(lines[_firstLine + row]);
            var start = row == _cursorRow ? Scroll(text, columns, cursor) : 0;
            var rest = text.AsSpan(start);
            var visible = rest[..DisplayWidth.PrefixLength(rest, columns)];
            output.Append(visible).Append(_ClearLineEnd);
            if (row == _cursorRow)
            {
                column += DisplayWidth.Of(visible[..Math.Min(cursor - start, visible.Length)]);
            }
        }

        var rows = count - 1 - _cursorRow;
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

        if (column > 0)
        {
            output.Append("\u001b[").Append(column).Append('C');
        }

        _write(output.ToString());
    }

    /// <summary>
    ///     The text of one row: tabs and line breaks in suggestions become spaces, and as one <c>_</c> per UTF-16 unit
    ///     every other Control character (an ESC from an accepted suggestion, for example), U+2028, U+2029, every Format
    ///     character outside its joining context and every <see cref="Blank" /> character (<see cref="Hidden" />; a bidi
    ///     control, for example), so the terminal gets none of them. A whole emoji tag sequence
    ///     (<see cref="TagSequenceLength" />) shows as it is. A combining mark shows only when the row shows a base before
    ///     it (a character that is not a mark nor Format) with only shown marks and shown joiners between; an
    ///     <see cref="InvisibleMark" /> shows only directly after a shown base or visible mark, and only one per base. Every
    ///     other mark is a <c>_</c> too. The result has the line's length, so indices into the line are indices into this.
    ///     A line break is not a base.
    /// </summary>
    private static string Displayed(string text)
    {
        return new DisplayedLine(text).Build();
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

        return category == UnicodeCategory.Format && OutOfJoiningContext(text, index);
    }

    /// <summary>
    ///     Whether the Format character at <paramref name="index" /> is outside its joining context: ZWNJ and ZWJ unless
    ///     between two <see cref="Joinable" /> characters, a Prepend number sign unless before one, and every other one.
    /// </summary>
    private static bool OutOfJoiningContext(string text, int index)
    {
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
        while (ScalarAt(text, end) is >= 0xE0020 and <= 0xE007E)
        {
            end += 2;
        }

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
    private int Scroll(string text, int columns, int cursorIndex)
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

        var cursor = ClusterOf(cursorIndex);
        if (cursor < start)
        {
            start = cursor;
        }

        // Forward, a cluster at a time, until the text up to the cursor fits; a cluster holding the cursor counts whole.
        var end = cursorIndex > bounds[cursor] ? bounds[cursor + 1] : cursorIndex;
        var before = DisplayWidth.Of(text.AsSpan(bounds[start], end - bounds[start]));
        while (before > columns && start < cursor)
        {
            before -= Columns(start);
            start++;
        }

        _scroll = bounds[start];

        return _scroll;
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
        return DisplayText.Safe(Displayed(text.ReplaceLineEndings("\n")));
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

    /// <summary>What handling one key leaves to <see cref="ReadLine" />.</summary>
    private enum KeyEffect
    {
        /// <summary>Nothing more: the key changed nothing, or already redrew what it changed.</summary>
        Handled,

        /// <summary>The line, the cursor or the list's state changed: update the list and redraw.</summary>
        Edited,

        /// <summary>The line is submitted.</summary>
        Submitted,

        /// <summary>Ctrl+C on an empty line.</summary>
        Interrupted,

        /// <summary>Ctrl+D on an empty line.</summary>
        EndOfInput,

        /// <summary>Esc (or Ctrl+D/Ctrl+C on an empty line) canceled a cancelable read.</summary>
        Canceled
    }

    /// <summary>
    ///     Builds <see cref="Displayed" />'s text one character, or one whole emoji tag sequence, at a time, remembering
    ///     what the row showed before it.
    /// </summary>
    private sealed class DisplayedLine(string text)
    {
        private readonly StringBuilder _builder = new(text.Length);

        // Whether the row shows a base before the next character with only shown marks and joiners after it, whether the
        // last character it shows is a base or a visible mark, and whether it shows an invisible mark on that base.
        private bool _based;
        private bool _direct;
        private bool _selected;

        public string Build()
        {
            for (var i = 0; i < text.Length;)
            {
                i += Append(i);
            }

            return _builder.ToString();
        }

        /// <summary>Appends the character or tag sequence at <paramref name="index" /> as the row shows it; returns its UTF-16 length.</summary>
        private int Append(int index)
        {
            var sequence = TagSequenceLength(text, index);
            var length = sequence > 0 ? sequence : ScalarLength(index);
            var c = text[index];
            var category = CharUnicodeInfo.GetUnicodeCategory(text, index);
            var mark = IsMark(category);
            var invisible = mark && InvisibleMark(ScalarAt(text, index));
            var shown = c is not ('\n' or '\t') && (sequence > 0 || Shows(index, mark, invisible));

            if (c is '\n' or '\t')
            {
                _builder.Append(' ');
            }
            else if (shown)
            {
                _builder.Append(text, index, length);
            }
            else
            {
                _builder.Append('_', length);
            }

            Track(c, category, shown, invisible);

            return length;
        }

        private static bool IsMark(UnicodeCategory category)
        {
            return category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark;
        }

        private int ScalarLength(int index)
        {
            return char.IsSurrogatePair(text, index) ? 2 : 1;
        }

        /// <summary>
        ///     Whether the row shows the character at <paramref name="index" />, which is not a line break, tab or tag
        ///     sequence: not <see cref="Hidden" />, and a mark only after a base, an invisible one only directly after the
        ///     base or a visible mark and once per base.
        /// </summary>
        private bool Shows(int index, bool mark, bool invisible)
        {
            if (Hidden(text, index))
            {
                return false;
            }

            if (!mark)
            {
                return true;
            }

            return invisible ? _direct && !_selected : _based;
        }

        /// <summary>Remembers what the row showed: a base, a mark, a joiner, or a placeholder that ends the base.</summary>
        private void Track(char c, UnicodeCategory category, bool shown, bool invisible)
        {
            // A tag sequence starts with U+1F3F4, a symbol, so it is a base.
            if (!shown)
            {
                _based = _direct = false;
            }
            else if (category == UnicodeCategory.Format)
            {
                (_based, _direct) = (_based && c is '\u200C' or '\u200D', false);
            }
            else if (IsMark(category))
            {
                (_direct, _selected) = (!invisible, _selected || invisible);
            }
            else
            {
                (_based, _direct, _selected) = (true, true, false);
            }
        }
    }
}
