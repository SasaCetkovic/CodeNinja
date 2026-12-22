using System.Runtime.InteropServices;

namespace CodeNinja.Cli;

/// <summary>
///     Standard implementation of <see cref="ITerminal" /> using System.Console and ANSI escape sequences.
///     Supports dimmed streaming reasoning, single-line collapse (`thought for &lt;n&gt;s`),
///     and dual Ctrl+C handling (turn cancel first, exit 1 second).
///     Tool activity goes to stdout; the terminal tracks whether the cursor is at the start of a line, so a block of tool
///     activity never continues a line of streamed text.
///     On a real console whose stdin and stdout are terminals and whose <c>TERM</c> is not <c>dumb</c>, <see cref="ReadLine" />
///     reads with a <see cref="LineEditor" /> offering <see cref="Suggestions" />, with Shift+Tab calling <see cref="Rotate" />
///     and Ctrl+G calling <see cref="Editor" />; there, Ctrl+C at the prompt is a key (it
///     clears a typed line, and on an empty one ends the session: <see cref="ReadLine" /> throws
///     <see cref="SessionInterruptedException" />, so the REPL is disposed and the process exits with code 1). Otherwise it
///     reads a plain line. The editor recalls the
///     lines submitted through this terminal with ↑/↓: every non-blank submission is kept, a line equal to the previous
///     entry once (the answers to the plan and handoff offers included), and <see cref="SetHistory" /> seeds it from a
///     resumed session's prompt history.
///     While the line editor reads, bracketed paste is on (<c>ESC[?2004h</c>), so a pasted block stays one line; it is
///     switched off (<c>ESC[?2004l</c>) when the read ends on any path, and, if the process ends during a read, by a
///     process-exit handler (exit, SIGINT) or by SIGTERM and SIGHUP handlers, which leave the signal's default action (ending
///     the process by the signal) in place. The plain reader writes no escape sequences.
/// </summary>
public partial class ConsoleTerminal : ITerminal, IDisposable
{
    // Request distinct Shift+Enter reports (xterm modifyOtherKeys level 1) only while reading, alongside bracketed paste.
    private const string _PasteModeOn = "\u001b[?2004h\u001b[>4;1m";
    private const string _PasteModeOff = "\u001b[>4;0m\u001b[?2004l";
    private const string _ClearScreen = "\u001b[H\u001b[2J";
    private const int _MaxCurrentLine = 1024;
    private readonly TurnCancellation _cancellation;

    private readonly TextWriter _error;

    // The lines the line editor recalls with ↑/↓, oldest first: the non-blank submissions of this process.
    private readonly List<string> _history = [];
    private readonly TextReader _in;

    private readonly bool _isRealConsole;

    // Whether a key can be read without waiting; null when the line editor does not take bracketed paste.
    private readonly Func<bool>? _keyAvailable;

    private readonly Action<int> _onExit;
    private readonly TextWriter _out;

    private readonly Func<ConsoleKeyInfo>? _readKey;

    // Whether stderr lines can be rewritten: a real console writing to the process's own, rewritable stderr, or the
    // rewritableError test seam.

    private readonly PosixSignalRegistration? _sigHupRegistration;

    // On a real console, the SIGTERM and SIGHUP handlers; null where registration failed.
    private readonly PosixSignalRegistration? _sigTermRegistration;
    private readonly bool _useLineEditor;
    private readonly ActivityIndicator? _activity;

    // The tool activity width; a tmux pane's view narrows it when its pane is split side by side (SetWidth).
    private int? _width;

    // Guards the writers and _atLineStart, so tool activity from concurrent calls sees the cursor position it follows.
    private readonly Lock _writeLock = new();

    private bool _atLineStart = true;

    // With the line editor in use, the end of stdout's current line (the prompt it redraws); empty at a line start.
    private string _currentLine = string.Empty;

    // The draft a preempted prompt read kept, and its cursor, which the next prompt read starts with.
    private string _draft = string.Empty;
    private int _draftCursor;

    // Whether bracketed paste is on now, so the process-exit and signal handlers switch it off.
    private volatile bool _pasteModeOn;
    private bool _reasoningRendered;

    // While the user composes a mid-turn steer or follow-up line, incoming turn output buffers here under _writeLock
    // so streamed text and tool activity never interleave with the compose row; flushed in order when composing ends.
    private bool _composingMidTurn;
    private readonly List<Action> _bufferedOutput = [];

    /// <param name="onExit">
    ///     What a Ctrl+C with no turn left to cancel does (the second press while a turn is cancelling, or a
    ///     SIGINT while nothing is registered): <see cref="Environment.Exit" /> when null. Ctrl+C on an empty line in the line
    ///     editor never calls it.
    /// </param>
    /// <param name="width">
    ///     The tool activity width; when null, <see cref="Console.WindowWidth" /> on a real console,
    ///     otherwise 80.
    /// </param>
    /// <param name="readKey">
    ///     Test seam: when set, <see cref="ReadLine" /> reads with the line editor, taking its keys from
    ///     this function and writing to the output writer, whether or not a console is attached; the console's Ctrl+C mode
    ///     is left alone unless this is a real console. Unset in production.
    /// </param>
    /// <param name="keyAvailable">
    ///     Test seam: with the line editor in use, whether a key can be read without waiting; when
    ///     set, the editor takes bracketed paste and the terminal switches paste mode on around each read, as it does on a
    ///     real console (where <see cref="Console.KeyAvailable" /> is used). Unset in production.
    /// </param>
    /// <param name="rewritableError">
    ///     Test seam: whether <see cref="CanReplaceErrorLine" /> is true; when null, it is true
    ///     only for the process's own stderr where <see cref="ErrorLineRewritable.Value" />. Unset in production.
    /// </param>
    /// <param name="useColor">
    ///     Test seam: whether ANSI colors are enabled; when null, enabled only on a real console when the stream is not
    ///     redirected, <c>TERM</c> is not <c>dumb</c>, and <c>NO_COLOR</c> is unset. Unset in production.
    /// </param>
    /// <param name="showActivityIndicator">
    ///     Test seam: whether <see cref="BeginActivity" /> draws the liveness dashes; when null, enabled only on a real
    ///     interactive console. Unset in production.
    /// </param>
    /// <param name="timeProvider">Test seam: clock driving the liveness indicator; <see cref="TimeProvider.System" /> when null.</param>
    /// <param name="activityInterval">Test seam: tick interval for the liveness indicator; 1 second when null.</param>
    public ConsoleTerminal(
        TextReader? inReader = null,
        TextWriter? outWriter = null,
        TextWriter? errorWriter = null,
        Action<int>? onExit = null,
        int? width = null,
        Func<ConsoleKeyInfo>? readKey = null,
        Func<bool>? keyAvailable = null,
        bool? rewritableError = null,
        bool? useColor = null,
        bool? showActivityIndicator = null,
        TimeProvider? timeProvider = null,
        TimeSpan? activityInterval = null)
    {
        _in = inReader ?? Console.In;
        _out = outWriter ?? Console.Out;
        _error = errorWriter ?? Console.Error;
        _onExit = onExit ?? (code => Environment.Exit(code));
        _cancellation = new TurnCancellation(() => _onExit(1));
        _isRealConsole = inReader == null && outWriter == null;
        CanReplaceErrorLine = rewritableError ?? (_isRealConsole && errorWriter == null && ErrorLineRewritable.Value);
        UseColor = useColor ?? (_isRealConsole && TerminalStyle.StdoutColorEnabled());
        UseErrorColor = useColor ?? (_isRealConsole && errorWriter == null && TerminalStyle.StderrColorEnabled());
        _width = width;
        _readKey = readKey;
        _useLineEditor = readKey != null || (_isRealConsole && IsInteractiveTerminal());
        if (_useLineEditor)
        {
            _keyAvailable = keyAvailable ?? (_isRealConsole ? () => Console.KeyAvailable : null);
        }

        if (showActivityIndicator ?? (_isRealConsole && _useLineEditor))
        {
            _activity = new ActivityIndicator(
                _out,
                _writeLock,
                () => _atLineStart && !_composingMidTurn,
                () => Width,
                UseColor,
                timeProvider,
                activityInterval);
        }

        if (_isRealConsole)
        {
            _cancellation.SubscribeToConsole();
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

            // .NET runs no ProcessExit handler on SIGTERM or SIGHUP.
            _sigTermRegistration = RegisterSignal(PosixSignal.SIGTERM);
            _sigHupRegistration = RegisterSignal(PosixSignal.SIGHUP);
        }
    }

    /// <summary>The suggestions the line editor shows while the user types; none when null.</summary>
    public ISuggestionSource? Suggestions { get; set; }

    /// <summary>
    ///     What Shift+Tab does in the line editor: returns the new prompt, or null to change nothing; Shift+Tab does nothing
    ///     when unset.
    /// </summary>
    public Func<string?>? Rotate { get; set; }

    /// <summary>
    ///     What Ctrl+G does in the line editor: given the typed text, returns the text to submit as the line, or null to
    ///     keep editing the typed text; Ctrl+G does nothing when null. On a real console it runs with the console's Ctrl+C
    ///     mode as it is outside a read, so a Ctrl+C reaches the turn cancellation while an external editor runs.
    /// </summary>
    public Func<string, string?>? Editor { get; set; }

    public void Dispose()
    {
        _activity?.Dispose();

        if (_isRealConsole)
        {
            _cancellation.UnsubscribeFromConsole();
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            _sigTermRegistration?.Dispose();
            _sigHupRegistration?.Dispose();
        }
    }

    public bool ReasoningVisible { get; set; } = true;

    public int Width => TerminalWidth.Resolve(_width, _isRealConsole);

    /// <summary>Fixes the tool activity width at <paramref name="width" /> columns: a tmux pane's view once its pane is narrower.</summary>
    internal void SetWidth(int width)
    {
        _width = width;
    }

    /// <summary>True when <see cref="ReadLine" /> reads with the line editor (or the <c>readKey</c> test seam is set).</summary>
    public bool IsInteractive => _useLineEditor;

    /// <summary>True on a real console whose stderr is not redirected and whose <c>TERM</c> is not <c>dumb</c>.</summary>
    public bool CanReplaceErrorLine { get; }

    /// <inheritdoc />
    public bool UseColor { get; }

    /// <inheritdoc />
    public bool UseErrorColor { get; }

    /// <inheritdoc />
    public IDisposable BeginActivity()
    {
        return _activity?.Begin() ?? NoOpDisposable.Instance;
    }

    /// <inheritdoc />
    public IDisposable PauseActivity()
    {
        return _activity?.Pause() ?? NoOpDisposable.Instance;
    }

    /// <inheritdoc />
    public void WritePrompt(string prompt)
    {
        lock (_writeLock)
        {
            if (_composingMidTurn)
            {
                _bufferedOutput.Add(() => WritePromptCore(prompt));

                return;
            }

            WritePromptCore(prompt);
        }
    }

    private void WritePromptCore(string prompt)
    {
        _activity?.BeforeOutputLocked();
        _out.Write(UseColor ? TerminalStyle.StylePrompt(prompt) : prompt);
        _out.Flush();

        if (!string.IsNullOrEmpty(prompt))
        {
            _atLineStart = prompt[^1] == '\n';
        }

        if (_useLineEditor)
        {
            var lineBreak = prompt.LastIndexOf('\n');
            var line = lineBreak >= 0 ? prompt[(lineBreak + 1)..] : _currentLine + prompt;
            _currentLine = line.Length > _MaxCurrentLine ? line[^_MaxCurrentLine..] : line;
        }
    }

    public void Write(string text)
    {
        lock (_writeLock)
        {
            if (_composingMidTurn)
            {
                _bufferedOutput.Add(() => WriteCore(text));

                return;
            }

            WriteCore(text);
        }
    }

    private void WriteCore(string text)
    {
        _activity?.BeforeOutputLocked();
        _out.Write(text);
        _out.Flush();
        if (!string.IsNullOrEmpty(text))
        {
            _atLineStart = text[^1] == '\n';
        }

        if (_useLineEditor)
        {
            var lineBreak = text.LastIndexOf('\n');
            var line = lineBreak >= 0 ? text[(lineBreak + 1)..] : _currentLine + text;
            _currentLine = line.Length > _MaxCurrentLine ? line[^_MaxCurrentLine..] : line;
        }
    }

    public void WriteLine(string? line = null)
    {
        lock (_writeLock)
        {
            if (_composingMidTurn)
            {
                _bufferedOutput.Add(() => WriteLineCore(line));

                return;
            }

            WriteLineCore(line);
        }
    }

    private void WriteLineCore(string? line)
    {
        _activity?.BeforeOutputLocked();

        if (line != null)
        {
            _out.WriteLine(line);
        }
        else
        {
            _out.WriteLine();
        }

        _out.Flush();
        _atLineStart = true;
        _currentLine = string.Empty;
    }

    public void WriteReasoningDelta(string delta)
    {
        if (!ReasoningVisible || string.IsNullOrEmpty(delta))
        {
            return;
        }

        lock (_writeLock)
        {
            if (_composingMidTurn)
            {
                _bufferedOutput.Add(() => WriteReasoningDeltaCore(delta));

                return;
            }

            WriteReasoningDeltaCore(delta);
        }
    }

    private void WriteReasoningDeltaCore(string delta)
    {
        _activity?.BeforeOutputLocked();
        _reasoningRendered = true;

        // ANSI 2m is dimmed / faint
        _out.Write(TerminalText.Dimmed(delta));
        _out.Flush();
        _atLineStart = delta[^1] == '\n';
        _currentLine = string.Empty;
    }

    public void CollapseReasoning(TimeSpan duration)
    {
        if (!ReasoningVisible)
        {
            return;
        }

        lock (_writeLock)
        {
            if (_composingMidTurn)
            {
                _bufferedOutput.Add(() => CollapseReasoningCore(duration));

                return;
            }

            CollapseReasoningCore(duration);
        }
    }

    private void CollapseReasoningCore(TimeSpan duration)
    {
        if (!_reasoningRendered)
        {
            return;
        }

        _activity?.BeforeOutputLocked();
        _reasoningRendered = false;

        // Clear current line if in an interactive ANSI terminal and print collapsed thought
        _out.WriteLine();
        _out.WriteLine(TerminalText.Thought(duration));
        _out.Flush();
        _atLineStart = true;
        _currentLine = string.Empty;
    }

    public void WriteRetry(string reason)
    {
        lock (_writeLock)
        {
            if (_composingMidTurn)
            {
                _bufferedOutput.Add(() => WriteRetryCore(reason));

                return;
            }

            WriteRetryCore(reason);
        }
    }

    private void WriteRetryCore(string reason)
    {
        _activity?.BeforeOutputLocked();
        var text = TerminalText.Retry(reason);
        _out.WriteLine(UseColor ? TerminalStyle.YellowText(text) : text);
        _out.Flush();
        _atLineStart = true;
        _currentLine = string.Empty;
    }

    public void WriteError(string error)
    {
        lock (_writeLock)
        {
            if (_composingMidTurn)
            {
                _bufferedOutput.Add(() => WriteErrorCore(error));

                return;
            }

            WriteErrorCore(error);
        }
    }

    private void WriteErrorCore(string error)
    {
        _activity?.BeforeOutputLocked();
        _error.WriteLine(UseErrorColor ? TerminalStyle.StyleErrorLine(error) : error);
        _error.Flush();

        // On a terminal both streams share the screen, so a whole stderr line leaves the cursor at a line start.
        _atLineStart = true;
        _currentLine = string.Empty;
    }

    /// <summary>
    ///     Rewrites the last stderr line in place where <see cref="CanReplaceErrorLine" />; otherwise writes the line as
    ///     <see cref="WriteError" /> does.
    /// </summary>
    public void ReplaceErrorLine(string line)
    {
        if (!CanReplaceErrorLine)
        {
            WriteError(line);

            return;
        }

        lock (_writeLock)
        {
            if (_composingMidTurn)
            {
                _bufferedOutput.Add(() => ReplaceErrorLineCore(line));

                return;
            }

            ReplaceErrorLineCore(line);
        }
    }

    private void ReplaceErrorLineCore(string line)
    {
        _activity?.BeforeOutputLocked();
        var formatted = UseErrorColor ? TerminalStyle.StyleErrorLine(line) : line;

        // Stdout left mid-line since the count line: moving up would land on the wrong row.
        if (!_atLineStart)
        {
            _error.WriteLine(formatted);
            _error.Flush();
            _atLineStart = true;
            _currentLine = string.Empty;

            return;
        }

        _error.Write(TerminalText.ReplacedErrorLine(formatted));
        _error.Flush();
        _atLineStart = true;
        _currentLine = string.Empty;
    }

    /// <summary>
    ///     Replaces the line editor's input history with <paramref name="entries" /> (oldest first), skipping blank entries
    ///     and consecutive duplicates, matching <see cref="AddToHistory" />.
    /// </summary>
    public void SetHistory(IEnumerable<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _history.Clear();

        foreach (var entry in entries)
        {
            AddHistoryEntry(entry);
        }
    }

    /// <summary>
    ///     With the line editor in use, writes <c>ESC[H</c> <c>ESC[2J</c> to stdout, leaving the cursor at a line start
    ///     with no prompt for the editor to redraw; otherwise writes nothing.
    /// </summary>
    public void ClearScreen()
    {
        if (!_useLineEditor)
        {
            return;
        }

        lock (_writeLock)
        {
            _activity?.BeforeOutputLocked();
            _out.Write(_ClearScreen);
            _out.Flush();
            _atLineStart = true;
            _currentLine = string.Empty;
        }
    }

    /// <summary>
    ///     Writes the block to stdout, after a line break when the last output left the cursor mid-line.
    /// </summary>
    public void WriteToolActivity(string lines)
    {
        if (string.IsNullOrEmpty(lines))
        {
            return;
        }

        lock (_writeLock)
        {
            if (_composingMidTurn)
            {
                _bufferedOutput.Add(() => WriteToolActivityCore(lines));

                return;
            }

            WriteToolActivityCore(lines);
        }
    }

    private void WriteToolActivityCore(string lines)
    {
        _activity?.BeforeOutputLocked();

        if (!_atLineStart)
        {
            _out.WriteLine();
        }

        _out.Write(lines);
        _out.Flush();
        _atLineStart = lines[^1] == '\n';
        _currentLine = string.Empty;
    }

    public string? ReadLine()
    {
        using var pause = PauseActivity();
        var line = _useLineEditor ? ReadEditedLine(null).Line : _in.ReadLine();

        // The user's Enter (or the REPL's own line break at end of input) ends the prompt line.
        EndPromptLine();

        return line;
    }

    /// <summary>
    ///     With the line editor and a key-availability check, a prompt read that <paramref name="preempt" /> can end while it
    ///     waits for a key: the prompt row is cleared and the draft kept, and the next prompt read starts with it, its cursor
    ///     where it was. Otherwise a plain <see cref="ReadLine" />, which is never preempted.
    /// </summary>
    public PromptRead ReadPromptLine(Func<bool> preempt)
    {
        ArgumentNullException.ThrowIfNull(preempt);

        if (!_useLineEditor || _keyAvailable is null)
        {
            return new PromptRead(ReadLine(), Preempted: false);
        }

        using var pause = PauseActivity();
        var result = ReadEditedLine(preempt);
        EndPromptLine();

        return result;
    }

    /// <summary>The first Ctrl+C also cancels the session chat's wake runs (<see cref="TurnCancellation.WakeCancellation" />).</summary>
    public void SetWakeCancellation(Func<bool> cancel)
    {
        lock (_cancellation.Gate)
        {
            _cancellation.WakeCancellation = cancel;
        }
    }

    /// <summary>A read ended the prompt's row: the cursor is at a line start with nothing on it to redraw.</summary>
    private void EndPromptLine()
    {
        lock (_writeLock)
        {
            _atLineStart = true;
            _currentLine = string.Empty;
        }
    }

    public IDisposable RegisterTurnCancellation(CancellationTokenSource cts)
    {
        return _cancellation.Register(cts);
    }

    private PosixSignalRegistration? RegisterSignal(PosixSignal signal)
    {
        try
        {
            return PosixSignalRegistration.Create(signal, OnTerminatingSignal);
        }
        catch
        {
            // Where the signal cannot be handled, ignore
            return null;
        }
    }

    private static bool IsInteractiveTerminal()
    {
        try
        {
            return !Console.IsInputRedirected && !Console.IsOutputRedirected &&
                   !string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     Reads the line with a <see cref="LineEditor" /> after the prompt already on the current line. Ctrl+C reaches the
    ///     editor as a key while it reads; on an empty line it ends the session with <see cref="SessionInterruptedException" />
    ///     (exit code 1, as Ctrl+C at the prompt always had), so the REPL is disposed on the way out.
    ///     Bracketed paste, when taken, is on only during the read: it is switched off before that exception. A submitted line
    ///     joins the history the next read recalls, unless it is blank or equal to the last entry.
    /// </summary>
    /// <param name="preempt">For a prompt read: ends it early (<see cref="LineEditor.ReadLine" />), keeping the draft; null for none.</param>
    /// <exception cref="SessionInterruptedException">Ctrl+C was pressed on an empty line.</exception>
    private PromptRead ReadEditedLine(Func<bool>? preempt)
    {
        string prompt;
        lock (_writeLock)
        {
            prompt = _currentLine;
        }

        var treatControlCAsInput = TakeControlCAsInput();

        // The external editor runs with the terminal as it is outside a read: bracketed paste off and Ctrl+C a signal.
        var hook = Editor;
        Func<string, string?>? editorHook = hook is null ? null : text => RunEditor(hook, text, treatControlCAsInput);

        var editor = new LineEditor(
            _readKey ?? (() => Console.ReadKey(intercept: true)),
            WriteEditorOutput,
            () => Width,
            Suggestions,
            _keyAvailable,
            _history,
            Rotate,
            editorHook,
            UseColor ? TerminalStyle.StylePrompt : null,
            UseColor ? TerminalStyle.StyleSubmittedCommand : null,
            _isRealConsole ? EditorHeight : null);

        // Only a prompt read starts with the draft a preempted one kept.
        var (draft, cursor) = preempt is null ? (string.Empty, 0) : (_draft, _draftCursor);
        LineEditorResult result;
        try
        {
            SwitchPasteOn();
            result = editor.ReadLine(prompt, draft, cursor, preempt);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // The terminal went away (stdin closed, hang-up): end of input, as for a plain read.
            return new PromptRead(null, Preempted: false);
        }
        finally
        {
            EndRead(treatControlCAsInput);
        }

        if (preempt is not null)
        {
            (_draft, _draftCursor) = result.Outcome == LineEditorOutcome.Preempted ? (result.Line ?? string.Empty, result.Cursor) : (string.Empty, 0);
        }

        switch (result.Outcome)
        {
            case LineEditorOutcome.Interrupted:
                throw new SessionInterruptedException();
            case LineEditorOutcome.Preempted:
                return new PromptRead(null, Preempted: true);
        }

        AddToHistory(result);

        return new PromptRead(result.Line, Preempted: false);
    }

    /// <summary>
    ///     On a real console, makes Ctrl+C a key for the read. Returns the console's mode before, to restore after it; false
    ///     elsewhere or when the mode cannot be read.
    /// </summary>
    private bool TakeControlCAsInput()
    {
        var treatControlCAsInput = false;

        if (_isRealConsole)
        {
            try
            {
                treatControlCAsInput = Console.TreatControlCAsInput;
                Console.TreatControlCAsInput = true;
            }
            catch
            {
            }
        }

        return treatControlCAsInput;
    }

    /// <summary>On a real console, sets the console's Ctrl+C mode, ignoring a console that refuses it.</summary>
    private void SetTreatControlCAsInput(bool value)
    {
        if (!_isRealConsole)
        {
            return;
        }

        try
        {
            Console.TreatControlCAsInput = value;
        }
        catch
        {
        }
    }

    private static int EditorHeight()
    {
        try
        {
            var height = Console.WindowHeight;

            return height > 0 ? height : 24;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or InvalidOperationException)
        {
            return 24;
        }
    }

    /// <summary>When the line editor takes bracketed paste, switches it on for the read.</summary>
    private void SwitchPasteOn()
    {
        if (_keyAvailable != null)
        {
            _pasteModeOn = true;
            WriteEditorOutput(_PasteModeOn);
        }
    }

    /// <summary>
    ///     Runs the editor <paramref name="hook" /> with bracketed paste off and the console's Ctrl+C mode as it was before
    ///     the read (<paramref name="treatControlCAsInput" />), and puts the read's modes back after it.
    /// </summary>
    private string? RunEditor(Func<string, string?> hook, string text, bool treatControlCAsInput)
    {
        if (_pasteModeOn)
        {
            WriteEditorOutput(_PasteModeOff);
            _pasteModeOn = false;
        }

        SetTreatControlCAsInput(treatControlCAsInput);
        try
        {
            return hook(text);
        }
        finally
        {
            SetTreatControlCAsInput(true);
            SwitchPasteOn();
        }
    }

    /// <summary>
    ///     Ends a read on any path: switches bracketed paste off, a terminal that went away aside, and restores the
    ///     console's Ctrl+C mode.
    /// </summary>
    private void EndRead(bool treatControlCAsInput)
    {
        if (_pasteModeOn)
        {
            try
            {
                WriteEditorOutput(_PasteModeOff);
            }
            catch (IOException)
            {
            }

            _pasteModeOn = false;
        }

        SetTreatControlCAsInput(treatControlCAsInput);
    }

    /// <summary>Adds a submitted line to the history, unless it is blank or equal to the last entry.</summary>
    private void AddToHistory(LineEditorResult result)
    {
        if (result is (LineEditorOutcome.Submitted, { } line))
        {
            AddHistoryEntry(line);
        }
    }

    /// <summary>Appends <paramref name="line" /> to the history unless it is blank or equal to the last entry.</summary>
    private void AddHistoryEntry(string? line)
    {
        if (!string.IsNullOrWhiteSpace(line) && (_history.Count == 0 || _history[^1] != line))
        {
            _history.Add(line);
        }
    }

    private void WriteEditorOutput(string text)
    {
        lock (_writeLock)
        {
            _out.Write(text);
            _out.Flush();
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        SwitchPasteOffAtEnd();
    }

    /// <summary>
    ///     Switches bracketed paste off when SIGTERM or SIGHUP ends the process during a read. It leaves
    ///     <see cref="PosixSignalContext.Cancel" /> false, so the signal still ends the process.
    /// </summary>
    private void OnTerminatingSignal(PosixSignalContext context)
    {
        SwitchPasteOffAtEnd();
    }

    /// <summary>
    ///     Switches bracketed paste off when the process ends during a read. It waits only briefly for the write lock, so a
    ///     thread that ends while holding it cannot hang the process's end.
    /// </summary>
    private void SwitchPasteOffAtEnd()
    {
        if (!_pasteModeOn)
        {
            return;
        }

        var locked = _writeLock.TryEnter(TimeSpan.FromMilliseconds(200));
        try
        {
            _out.Write(_PasteModeOff);
            _out.Flush();
            _pasteModeOn = false;
        }
        catch
        {
            // The terminal is gone; there is nothing left to restore.
        }
        finally
        {
            if (locked)
            {
                _writeLock.Exit();
            }
        }
    }

    /// <summary>
    ///     Handles one Ctrl+C: the first cancels the running turn; a second, or one with no turn running, exits with code 1.
    /// </summary>
    public void HandleCancelKey(ConsoleCancelEventArgs? e = null)
    {
        _cancellation.Handle(e);
    }
}
