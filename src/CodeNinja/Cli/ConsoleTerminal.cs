using System.Runtime.InteropServices;

namespace CodeNinja.Cli;

public partial class ConsoleTerminal : ITerminal, IDisposable
{
    // Bracketed paste keeps multiline pastes together. xterm modifyOtherKeys level 1 distinguishes Shift+Enter from Enter.
    private const string _PasteModeOn = "\u001b[?2004h\u001b[>4;1m";
    private const string _PasteModeOff = "\u001b[>4;0m\u001b[?2004l";
    private const string _ClearScreen = "\u001b[H\u001b[2J";
    private const int _MaxCurrentLine = 1024;
    private readonly TurnCancellation _cancellation;

    private readonly TextWriter _error;

    private readonly List<string> _history = [];
    private readonly TextReader _in;

    private readonly bool _isRealConsole;
    private readonly Func<bool>? _keyAvailable;

    private readonly Action<int> _onExit;
    private readonly TextWriter _out;

    private readonly Func<ConsoleKeyInfo>? _readKey;

    private readonly PosixSignalRegistration? _sigHupRegistration;
    private readonly PosixSignalRegistration? _sigTermRegistration;
    private readonly bool _useLineEditor;
    private readonly ActivityIndicator? _activity;

    // A side-by-side tmux split can narrow the pane after startup.
    private int? _width;

    // Lock the writers and _atLineStart together so concurrent tool output never continues a line of streamed text.
    private readonly Lock _writeLock = new();

    private bool _atLineStart = true;

    // The line editor needs the prompt already written to stdout for redraws.
    private string _currentLine = string.Empty;

    // A wake or an automatic follow-up can have its own unfinished edit before the prompt resumes.
    private readonly LinkedList<(string Text, int Cursor)> _promptDrafts = new();
    private LineEditorResult? _unfinishedPaste;

    // Exit and signal handlers can interrupt a read and must know whether to restore the terminal.
    private volatile bool _pasteModeOn;
    private volatile bool _terminalLost;
    private bool _reasoningRendered;

    // Buffer turn output under _writeLock so it can't overwrite the line the user is composing.
    private bool _composingMidTurn;
    private readonly List<Action> _bufferedOutput = [];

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

    public ISuggestionSource? Suggestions { get; set; }

    public Func<string?>? Rotate { get; set; }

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

    internal void SetWidth(int width)
    {
        _width = width;
    }

    public bool IsInteractive => _useLineEditor;

    // Like editor controls, OSC frames must bypass buffered turn output and never become part of a redrawn prompt.
    Action<string>? ITerminal.OscWriter => _isRealConsole && _useLineEditor && _readKey is null && !_terminalLost ? WriteEditorOutput : null;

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

    public void SetHistory(IEnumerable<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _history.Clear();

        foreach (var entry in entries)
        {
            AddHistoryEntry(entry);
        }
    }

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

    // A blocking read can't check for preemption while it waits for a key.
    public PromptRead ReadPromptLine(Func<bool> preempt) => ReadPromptLine(preempt, null);

    public void ClearPromptDraft()
    {
        _promptDrafts.Clear();
        if (_unfinishedPaste is { } pending)
        {
            // Forget the old session's text but drain the rest of its paste before accepting new input.
            _unfinishedPaste = pending with { Line = null, Cursor = 0 };
        }
    }

    private void FinishInterruptedPaste(LineEditor editor)
    {
        if (_unfinishedPaste is not { } pending)
        {
            return;
        }

        _unfinishedPaste = null;
        var draft = editor.FinishPaste(pending);
        if (pending.Line is not null && draft.Text.Length > 0)
        {
            _promptDrafts.AddLast(draft);
        }
    }

    public PromptRead ReadPromptLine(Func<bool> preempt, IInputDrafts? drafts)
    {
        ArgumentNullException.ThrowIfNull(preempt);

        if (!_useLineEditor || _keyAvailable is null)
        {
            return new PromptRead(ReadLine(), Preempted: false);
        }

        using var pause = PauseActivity();
        var result = ReadEditedLine(preempt, drafts);
        EndPromptLine();

        return result;
    }

    public void SetWakeCancellation(Func<bool> cancel)
    {
        lock (_cancellation.Gate)
        {
            _cancellation.WakeCancellation = cancel;
        }
    }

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

    /// <exception cref="SessionInterruptedException">
    ///     Ctrl+C on an empty line must unwind the REPL so it can dispose the session before exiting with code 1.
    /// </exception>
    private PromptRead ReadEditedLine(Func<bool>? preempt, IInputDrafts? drafts = null)
    {
        string prompt;
        lock (_writeLock)
        {
            prompt = _currentLine;
        }

        var treatControlCAsInput = TakeControlCAsInput();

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
            _isRealConsole ? EditorHeight : null)
        {
            RecallInput = drafts is null ? null : () => drafts.TakeDraft() is { } draft ? (draft.Text, null) : null,
            DiscardDraft = drafts is null ? null : () =>
            {
                if (drafts.TakeDraft() is null)
                {
                    return "No unsent drafts.";
                }

                return "Draft discarded. " + (drafts.Hint ?? "No unsent drafts.");
            }
        };

        LineEditorResult result;
        try
        {
            SwitchPasteOn();
            FinishInterruptedPaste(editor);

            // A non-prompt read mustn't consume the user's unfinished prompt.
            var (draft, cursor) = (string.Empty, 0);
            if (preempt is not null && _promptDrafts.First is { } first)
            {
                (draft, cursor) = first.Value;
                _promptDrafts.RemoveFirst();
            }

            result = editor.ReadLine(prompt, draft, cursor, preempt);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // The terminal went away. End the loop like EOF, but leave the recovery command armed.
            _terminalLost = true;
            return new PromptRead(null, Preempted: false);
        }
        finally
        {
            EndRead(treatControlCAsInput);
        }

        switch (result.Outcome)
        {
            case LineEditorOutcome.Interrupted:
                throw new SessionInterruptedException();
            case LineEditorOutcome.Preempted:
                if (!string.IsNullOrEmpty(result.Line))
                {
                    _promptDrafts.AddFirst((result.Line, result.Cursor));
                }

                return new PromptRead(null, Preempted: true);
        }

        AddToHistory(result);

        return new PromptRead(result.Line, Preempted: false);
    }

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

    private void SwitchPasteOn()
    {
        if (_keyAvailable != null)
        {
            _pasteModeOn = true;
            WriteEditorOutput(_PasteModeOn);
        }
    }

    // Ctrl+C must still reach turn cancellation while the external editor runs.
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

    private void EndRead(bool treatControlCAsInput)
    {
        SwitchPasteOff();
        SetTreatControlCAsInput(treatControlCAsInput);
    }

    private void SwitchPasteOff()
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
    }

    private void AddToHistory(LineEditorResult result)
    {
        if (result is (LineEditorOutcome.Submitted, { } line))
        {
            AddHistoryEntry(line);
        }
    }

    public void AddHistoryEntry(string? line)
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

    // Leave context.Cancel false so the signal still ends the process.
    private void OnTerminatingSignal(PosixSignalContext context)
    {
        _terminalLost = true;
        SwitchPasteOffAtEnd();
    }

    // Waiting indefinitely would hang shutdown if a thread exited while holding the write lock.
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

    public void HandleCancelKey(ConsoleCancelEventArgs? e = null)
    {
        _cancellation.Handle(e);
    }
}
