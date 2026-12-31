using System.Globalization;
using System.Text;

namespace CodeNinja.Cli;

public sealed record Suggestion(string Item, string Description = "");

// The replacement range [Start, End) covers the whole token, even when the cursor is in the middle.
public sealed record SuggestionList(int Start, int End, IReadOnlyList<Suggestion> Items, bool AppendSpace);

public interface ISuggestionSource
{
    void BeginPrompt();

    SuggestionList? Suggest(string line, int cursor);
}

public readonly record struct LineEditorResult(LineEditorOutcome Outcome, string? Line)
{
    // A preempted read needs both the draft and the cursor to resume editing.
    public int Cursor { get; init; }

    // A turn can stop between CR and LF or partway through the closing paste marker.
    internal (bool AfterReturn, int EndPrefix)? UnfinishedPaste { get; init; }
}

public sealed partial class LineEditor
{
    public const int MaxRows = 8;

    private const int _MinInputColumns = 8;

    private static readonly TimeSpan _PreemptPoll = TimeSpan.FromMilliseconds(20);

    private const string _Inverse = "\u001b[7m";
    private const string _Dim = "\u001b[2m";
    private const string _Reset = "\u001b[0m";
    private const string _ClearLineEnd = "\u001b[K";
    private const string _ClearScreenEnd = "\u001b[J";

    private const string _PasteStart = "[200~";

    private const string _PasteEnd = "\u001b[201~";
    private static readonly TimeSpan _PasteRecoveryIdle = TimeSpan.FromSeconds(1);

    // Some terminals send Shift+Tab as ESC [ Z instead of a modified Tab key.
    private const string _BackTab = "[Z";
    private readonly Func<string, string?>? _editor;
    private readonly IReadOnlyList<string> _history;
    private readonly Func<bool>? _keyAvailable;
    private readonly StringBuilder _paste = new();

    private readonly Func<ConsoleKeyInfo> _readKey;

    // An incomplete escape sequence may be ordinary input, so lookahead must be reversible.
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

    // Reserve _history.Count for the draft so navigating back restores unsent text.
    private int _historyIndex;

    private string? _listToken;

    // A pasted CRLF must count as a single line break.
    private bool _pastedReturn;
    private bool _pasting;
    private int _pasteEndPrefix;

    private string _prompt = string.Empty;
    private int _scroll;
    private int _firstLine;
    // Physical offset from the top of the last redraw, even when the next edit removes line breaks.
    private int _cursorRow;
    private bool _escapeCancels;
    private bool _tabRotates;
    private bool _clearOnSubmit;

    // Read keys without echo because the editor redraws the input. Stylers must preserve
    // the measured column width and reset ANSI attributes before subsequent output.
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

    // A recall may also switch the compose prompt between steer> and queue>.
    internal Func<(string Text, string? Prompt)?>? RecallInput { get; init; }
    internal Func<string>? DiscardDraft { get; init; }
    internal bool PreemptPaste { get; init; }

    private string Text { get; set; } = string.Empty;

    private int Cursor { get; set; }

    private SuggestionList? List { get; set; }

    private int Highlight { get; set; }

    private int Top { get; set; }

    // Share escape lookahead with the editor. An idle Esc is ignored, but any keys read after it still belong to the listener.
    internal bool TryReadMidTurnKey(out ConsoleKeyInfo key, out bool paste)
    {
        key = default;
        paste = false;
        if (_replay.Count == 0 && _keyAvailable?.Invoke() != true)
        {
            return false;
        }

        key = Next();
        paste = IsEscape(key) && ReadMarker(_PasteStart);

        return true;
    }

    private static bool IsEscape(ConsoleKeyInfo key) => key.Key == ConsoleKey.Escape || key.KeyChar == '\u001b';

    // The caller has already printed the prompt at the start of the row.
    public LineEditorResult ReadLine(
        string prompt,
        string initialText = "",
        int initialCursor = 0,
        Func<bool>? preempt = null,
        bool escapeCancels = false,
        bool tabRotates = false,
        bool clearOnSubmit = false,
        bool startInPaste = false)
    {
        _escapeCancels = escapeCancels;
        _tabRotates = tabRotates;
        _clearOnSubmit = clearOnSubmit;
        Reset(prompt, initialText ?? string.Empty, initialCursor);
        if (startInPaste)
        {
            StartPaste();
        }

        BeginSuggestions();
        if (Text.Length > 0)
        {
            Render();
        }

        while (true)
        {
            if (preempt is not null && (!_pasting || PreemptPaste) && WaitForKeyOrPreemption(preempt))
            {
                (bool, int)? unfinished = null;
                if (_pasting)
                {
                    unfinished = (_pastedReturn, _pasteEndPrefix);
                    InsertPaste();
                }

                ClearInput();

                return new LineEditorResult(LineEditorOutcome.Preempted, Text) { Cursor = Cursor, UnfinishedPaste = unfinished };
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

    // The next reader owns the stream, even if it is another listener or an offer rather than the prompt for this draft.
    internal (string Text, int Cursor) FinishPaste(LineEditorResult draft)
    {
        Text = draft.Line ?? string.Empty;
        Cursor = draft.Cursor;
        StartPaste();
        (_pastedReturn, _pasteEndPrefix) = draft.UnfinishedPaste!.Value;

        var first = true;
        while (WaitForPasteChunk())
        {
            var key = Next();
            if (first && draft.Line is not null && (key.Key == ConsoleKey.Enter || key.KeyChar == '\r') && !WaitForPasteChunk())
            {
                // A lone Enter after a truncated paste belongs to the resumed editor, not the lost end marker.
                _replay.Add(key);
                break;
            }

            first = false;
            if (!ReadPasteKey(key, IsEscape(key)))
            {
                return (Text, Cursor);
            }
        }

        InsertPaste();

        return (Text, Cursor);
    }

    private bool WaitForPasteChunk()
    {
        var start = Environment.TickCount64;
        while (!_keyAvailable!())
        {
            if (Environment.TickCount64 - start >= _PasteRecoveryIdle.TotalMilliseconds)
            {
                return false;
            }

            Thread.Sleep(_PreemptPoll);
        }

        return true;
    }

    private bool WaitForKeyOrPreemption(Func<bool> preempt)
    {
        if (_keyAvailable is null || _replay.Count > 0)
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
        // Lookahead after a non-marker Esc may still contain the first keys of this edit.
        _pasting = false;
        _paste.Clear();
        _historyIndex = _history.Count;
        _draft = string.Empty;
    }

    private void BeginSuggestions()
    {
        try
        {
            _suggestions?.BeginPrompt();
        }
        catch (Exception)
        {
            // A broken suggestion source must not prevent typing.
        }
    }

    private KeyEffect HandleKey(ConsoleKeyInfo key)
    {
        var escape = IsEscape(key);

        if (_pasting)
        {
            return ReadPasteKey(key, escape) ? KeyEffect.Handled : KeyEffect.Edited;
        }

        if (escape && ReadMarker(_PasteStart))
        {
            StartPaste();

            return KeyEffect.Handled;
        }

        if ((escape && ReadMarker(_BackTab)) || IsShiftTab(key))
        {
            return RotatePrompt();
        }

        // CSI-u and xterm modifyOtherKeys encode Shift+Enter as a sequence instead of a modified key.
        if (escape && (ReadMarker("[13;2u") || ReadMarker("[27;2;13~")))
        {
            return InsertTyped('\n');
        }

        if (escape && ReadAltKey() is { } alt)
        {
            return HandleEditingKey(alt, escape: false);
        }

        return HandleEditingKey(key, escape);
    }

    private KeyEffect HandleEditingKey(ConsoleKeyInfo key, bool escape)
    {
        return key switch
        {
            _ when IsRecallKey(key) && RecallInput != null => RetrieveInput(discard: false),
            _ when IsControlKey(key, '\u0018', ConsoleKey.X) && DiscardDraft != null => RetrieveInput(discard: true),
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

    internal static bool IsRecallKey(ConsoleKeyInfo key) => IsControlKey(key, '\u0012', ConsoleKey.R);

    private KeyEffect RetrieveInput(bool discard)
    {
        string? notice = null;
        if (Text.Length > 0)
        {
            notice = discard ? "Clear the line, then press Ctrl+X to discard." : "Clear the line, then press Ctrl+R to recall.";
        }
        else if (discard)
        {
            notice = DiscardDraft!();
        }
        else if (RecallInput!() is { } recalled)
        {
            Clear();
            Text = recalled.Text;
            Cursor = Text.Length;
            _prompt = recalled.Prompt ?? _prompt;
            List = null;
        }
        else
        {
            notice = "Nothing to recall.";
        }

        if (notice is not null)
        {
            ClearInput();
            _write(notice + "\r\n");
        }

        Render();

        return KeyEffect.Handled;
    }

    private static bool IsControlKey(ConsoleKeyInfo key, char character, ConsoleKey letter)
    {
        return key.KeyChar == character ||
               ((key.Modifiers & ConsoleModifiers.Control) != 0 && key.Key == letter && !IsAltGr(key));
    }

    // Windows reports AltGr as Ctrl+Alt, so typing | on a Croatian keyboard can look like Ctrl+W.
    private static bool IsAltGr(ConsoleKeyInfo key)
    {
        const ConsoleModifiers altGr = ConsoleModifiers.Control | ConsoleModifiers.Alt;

        return (key.Modifiers & altGr) == altGr && key.KeyChar != '\0' && !char.IsControl(key.KeyChar);
    }

    private static bool IsShiftTab(ConsoleKeyInfo key)
    {
        return key.Key == ConsoleKey.Tab && (key.Modifiers & ConsoleModifiers.Shift) != 0;
    }

    internal static bool IsTyped(ConsoleKeyInfo key)
    {
        // AltGr produces text; Alt alone is reserved for editing shortcuts.
        return (key.Modifiers & ConsoleModifiers.Alt) == 0 ? !char.IsControl(key.KeyChar) : IsAltGr(key);
    }

    private void StartPaste()
    {
        _pasting = true;
        _pastedReturn = false;
        _pasteEndPrefix = 0;
        _paste.Clear();
    }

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

    private KeyEffect AcceptHighlighted()
    {
        if (List is not { } list)
        {
            return _tabRotates ? RotatePrompt() : KeyEffect.Handled;
        }

        Accept(list);

        return KeyEffect.Edited;
    }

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

    private KeyEffect MoveVertically(int step)
    {
        if (List is { } list)
        {
            Highlight = (Highlight + step + list.Items.Count) % list.Items.Count;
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

    private KeyEffect DeleteForward()
    {
        if (Cursor == Text.Length)
        {
            return KeyEffect.Handled;
        }

        Text = Text.Remove(Cursor, ClusterLengthAt(Cursor));

        return KeyEffect.Edited;
    }

    private KeyEffect InsertTyped(char c)
    {
        Text = Text.Insert(Cursor, c.ToString());
        Cursor++;

        return KeyEffect.Edited;
    }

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

    private bool ReadMarker(string marker)
    {
        if (_keyAvailable is null)
        {
            return false;
        }

        var read = new List<ConsoleKeyInfo>();
        foreach (var expected in marker)
        {
            if (_replay.Count == 0 && !_keyAvailable())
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

    private void InsertPaste()
    {
        Text = Text.Insert(Cursor, _paste.ToString());
        Cursor += _paste.Length;
        _pasting = false;
        _paste.Clear();
    }

    private bool ReadPasteKey(ConsoleKeyInfo key, bool escape)
    {
        var afterReturn = _pastedReturn;
        _pastedReturn = false;
        if (_pasteEndPrefix > 0)
        {
            if (key.KeyChar == _PasteEnd[_pasteEndPrefix])
            {
                if (++_pasteEndPrefix < _PasteEnd.Length)
                {
                    return true;
                }

                InsertPaste();

                return false;
            }

            // A false alarm: paste the printable prefix but not the escape itself.
            _paste.Append(_PasteEnd, 1, _pasteEndPrefix - 1);
            _pasteEndPrefix = 0;
        }

        if (escape)
        {
            _pasteEndPrefix = 1;

            return true;
        }

        if (IsControlKey(key, '\u0003', ConsoleKey.C))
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

    private void Clear()
    {
        Text = string.Empty;
        Cursor = 0;
        _dismissedToken = null;
        _historyIndex = _history.Count;
        _draft = string.Empty;
    }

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

    // Editing needs the original grapheme boundaries. A private-use character and its mark,
    // for example, form one cluster but display as two placeholders.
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

    private void Accept(SuggestionList list)
    {
        var insert = list.Items[Highlight].Item + (list.AppendSpace ? " " : string.Empty);
        Text = Text[..list.Start] + insert + Text[list.End..];
        Cursor = list.Start + insert.Length;
        _dismissedToken = null;
    }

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
    }

    private int RenderSuggestions(StringBuilder output, int width, int availableRows)
    {
        if (List is not { } list || availableRows == 0)
        {
            // In a one-row pane Enter must submit the line, not accept an invisible suggestion.
            List = null;
            return 0;
        }

        var rows = Math.Min(availableRows, Math.Min(MaxRows, list.Items.Count));
        // Keep the selection visible, then backfill the list if the pane grew.
        Top = Math.Clamp(Top, Highlight - rows + 1, Highlight);
        Top = Math.Clamp(Top, 0, list.Items.Count - rows);
        var itemWidth = list.Items.Skip(Top).Take(rows).Max(s => DisplayWidth.Of(SuggestionText(s.Item)));
        for (var i = Top; i < Top + rows; i++)
        {
            output.Append("\r\n").Append(Row(list.Items[i], itemWidth, width, i == Highlight)).Append(_ClearLineEnd);
        }

        return rows;
    }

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

    // Scrollback should include the entire submission, even when only part of the draft was visible.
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

    // Leave the last column free to avoid terminal auto-wrap.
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
        var height = lines.Length == 1 && List is null ? 1 : Math.Max(1, _height?.Invoke() ?? 24);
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
        rows += RenderSuggestions(output, width - 1, height - count);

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

    // Keep terminal escapes and bidi controls out of the display. One placeholder per UTF-16
    // unit preserves cursor indices without changing the text submitted.
    private static string Displayed(string text)
    {
        return new DisplayedLine(text).Build();
    }

    // The grapheme joiner, Khmer inherent vowels and variation selectors are marks with no visible glyph.
    private static bool InvisibleMark(int scalar)
    {
        return scalar is 0x034F or 0x17B4 or 0x17B5 or >= 0x180B and <= 0x180D or 0x180F or >= 0xFE00 and <= 0xFE0F
            or >= 0xE0100 and <= 0xE01EF;
    }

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

    // Joiners and Prepend signs can be part of a grapheme (Unicode 16, UAX #29).
    // Outside that context they would hide input.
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

    private static bool Joinable(string text, int index)
    {
        return index >= 0 && index < text.Length && !Blank(text, index) && CharUnicodeInfo.GetUnicodeCategory(text, index) is not (
            UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
    }

    // Hangul fillers can render blank despite being letters. The runtime also treats characters
    // added after its Unicode version as unassigned.
    private static bool Blank(string text, int index)
    {
        return CharUnicodeInfo.GetUnicodeCategory(text, index) is UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
                   or UnicodeCategory.OtherNotAssigned
               || text[index] is '\u115F' or '\u1160' or '\u3164' or '\uFFA0';
    }

    // Subdivision flags need their invisible tag characters, but only in a complete sequence.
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

    private static int ScalarAt(string text, int index)
    {
        return index < text.Length && Rune.TryGetRuneAt(text, index, out var rune) ? rune.Value : -1;
    }

    private int Scroll(string text, int columns, int cursorIndex)
    {
        var bounds = new List<int>();
        for (var i = 0; i < text.Length; i += DisplayWidth.ClusterLength(text.AsSpan(i)))
        {
            bounds.Add(i);
        }

        bounds.Add(text.Length);
        var last = bounds.Count - 1;

        // An edit can join the characters around the cursor, leaving it inside a cluster.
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

        // Backfill the row after a deletion so the old scroll offset doesn't leave it half empty.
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

    // Match ToolActivityRenderer.Fit's sanitization so the measured width matches the rendered row.
    private static string SuggestionText(string text)
    {
        return DisplayText.Safe(Displayed(text.ReplaceLineEndings("\n")));
    }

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

    private enum KeyEffect
    {
        Handled,
        Edited,
        Submitted,
        Interrupted,
        EndOfInput,
        Canceled
    }

    private sealed class DisplayedLine(string text)
    {
        private readonly StringBuilder _builder = new(text.Length);

        // A visible mark can follow a joiner, but an invisible selector needs direct contact
        // with a base or visible mark and is limited to one per base.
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
