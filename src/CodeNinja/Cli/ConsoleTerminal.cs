using System.Runtime.InteropServices;

namespace CodeNinja.Cli;

/// <summary>
///     Standard implementation of <see cref="ITerminal" /> using System.Console and ANSI escape sequences.
///     Supports dimmed streaming reasoning, single-line collapse (`thought for &lt;n&gt;s`),
///     and dual Ctrl+C handling (turn cancel first, exit 1 second) (AC).
///     Tool activity goes to stdout; the terminal tracks whether the cursor is at the start of a line, so a block of tool
///     activity never continues a line of streamed text.
///     On a real console whose stdin and stdout are terminals and whose <c>TERM</c> is not <c>dumb</c>, <see cref="ReadLine" />
///     reads with a <see cref="LineEditor" /> offering <see cref="Suggestions" />, with Shift+Tab calling <see cref="Rotate" />
///     and Ctrl+G calling <see cref="Editor" />; there, Ctrl+C at the prompt is a key (it
///     clears a typed line, and exits with code 1 on an empty one). Otherwise it reads a plain line. The editor recalls the
///     lines submitted through this terminal with ↑/↓: every non-blank submission is kept, a line equal to the previous
///     entry once, in memory only for the life of this terminal (the answers to the plan and handoff offers included).
///     While the line editor reads, bracketed paste is on (<c>ESC[?2004h</c>), so a pasted block stays one line; it is
///     switched off (<c>ESC[?2004l</c>) when the read ends on any path, and, if the process ends during a read, by a
///     process-exit handler (exit, SIGINT) or by SIGTERM and SIGHUP handlers, which leave the signal's default action (ending
///     the process by the signal) in place. The plain reader writes no escape sequences.
/// </summary>
public class ConsoleTerminal : ITerminal, IDisposable
{
    private const string PasteModeOn = "\u001b[?2004h";
    private const string PasteModeOff = "\u001b[?2004l";
    private const int MaxCurrentLine = 1024;
    private readonly object _cancellationLock = new();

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

    private readonly int? _width;

    // Guards the writers and _atLineStart, so tool activity from concurrent calls sees the cursor position it follows.
    private readonly object _writeLock = new();
    private CancellationTokenSource? _activeCts;

    private bool _atLineStart = true;

    // With the line editor in use, the end of stdout's current line (the prompt it redraws); empty at a line start.
    private string _currentLine = string.Empty;

    // Whether bracketed paste is on now, so the process-exit and signal handlers switch it off.
    private volatile bool _pasteModeOn;
    private bool _reasoningRendered;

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
    public ConsoleTerminal(
        TextReader? inReader = null,
        TextWriter? outWriter = null,
        TextWriter? errorWriter = null,
        Action<int>? onExit = null,
        int? width = null,
        Func<ConsoleKeyInfo>? readKey = null,
        Func<bool>? keyAvailable = null,
        bool? rewritableError = null)
    {
        _in = inReader ?? Console.In;
        _out = outWriter ?? Console.Out;
        _error = errorWriter ?? Console.Error;
        _onExit = onExit ?? (code => Environment.Exit(code));
        _isRealConsole = inReader == null && outWriter == null;
        CanReplaceErrorLine = rewritableError ?? (_isRealConsole && errorWriter == null && ErrorLineRewritable.Value);
        _width = width;
        _readKey = readKey;
        _useLineEditor = readKey != null || (_isRealConsole && IsInteractiveTerminal());
        if (_useLineEditor) _keyAvailable = keyAvailable ?? (_isRealConsole ? () => Console.KeyAvailable : null);

        if (_isRealConsole)
        {
            try
            {
                Console.CancelKeyPress += OnCancelKeyPress;
            }
            catch
            {
                // In environments where Console.CancelKeyPress is not supported, ignore
            }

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
        if (_isRealConsole)
        {
            try
            {
                Console.CancelKeyPress -= OnCancelKeyPress;
            }
            catch
            {
            }

            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            _sigTermRegistration?.Dispose();
            _sigHupRegistration?.Dispose();
        }
    }

    public bool ReasoningVisible { get; set; } = true;

    public int Width => TerminalWidth.Resolve(_width, _isRealConsole);

    /// <summary>True when <see cref="ReadLine" /> reads with the line editor (or the <c>readKey</c> test seam is set).</summary>
    public bool IsInteractive => _useLineEditor;

    /// <summary>True on a real console whose stderr is not redirected and whose <c>TERM</c> is not <c>dumb</c>.</summary>
    public bool CanReplaceErrorLine { get; }

    public void Write(string text)
    {
        lock (_writeLock)
        {
            _out.Write(text);
            _out.Flush();
            if (!string.IsNullOrEmpty(text)) _atLineStart = text[^1] == '\n';
            if (_useLineEditor)
            {
                var lineBreak = text.LastIndexOf('\n');
                var line = lineBreak >= 0 ? text[(lineBreak + 1)..] : _currentLine + text;
                _currentLine = line.Length > MaxCurrentLine ? line[^MaxCurrentLine..] : line;
            }
        }
    }

    public void WriteLine(string? line = null)
    {
        lock (_writeLock)
        {
            if (line != null)
                _out.WriteLine(line);
            else
                _out.WriteLine();

            _out.Flush();
            _atLineStart = true;
            _currentLine = string.Empty;
        }
    }

    public void WriteReasoningDelta(string delta)
    {
        if (!ReasoningVisible || string.IsNullOrEmpty(delta)) return;

        _reasoningRendered = true;
        lock (_writeLock)
        {
            // ANSI 2m is dimmed / faint
            _out.Write($"\u001b[2m{delta}\u001b[0m");
            _out.Flush();
            _atLineStart = delta[^1] == '\n';
            _currentLine = string.Empty;
        }
    }

    public void CollapseReasoning(TimeSpan duration)
    {
        if (!ReasoningVisible || !_reasoningRendered) return;

        _reasoningRendered = false;
        var seconds = Math.Max(1, (int)Math.Round(duration.TotalSeconds));
        lock (_writeLock)
        {
            // Clear current line if in an interactive ANSI terminal and print collapsed thought
            _out.WriteLine();
            _out.WriteLine($"\u001b[2mthought for {seconds}s\u001b[0m");
            _out.Flush();
            _atLineStart = true;
            _currentLine = string.Empty;
        }
    }

    public void WriteRetry(string reason)
    {
        lock (_writeLock)
        {
            _out.WriteLine($"↻ retrying: {reason}");
            _out.Flush();
            _atLineStart = true;
            _currentLine = string.Empty;
        }
    }

    public void WriteError(string error)
    {
        lock (_writeLock)
        {
            _error.WriteLine(error);
            _error.Flush();

            // On a terminal both streams share the screen, so a whole stderr line leaves the cursor at a line start.
            _atLineStart = true;
            _currentLine = string.Empty;
        }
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
            // Stdout left mid-line since the count line: moving up would land on the wrong row.
            if (!_atLineStart)
            {
                _error.WriteLine(line);
                _error.Flush();
                _atLineStart = true;
                _currentLine = string.Empty;

                return;
            }

            _error.Write(ErrorLineRewritable.Replace + line + "\n");
            _error.Flush();
            _atLineStart = true;
            _currentLine = string.Empty;
        }
    }

    /// <summary>
    ///     Writes the block to stdout, after a line break when the last output left the cursor mid-line.
    /// </summary>
    public void WriteToolActivity(string lines)
    {
        if (string.IsNullOrEmpty(lines)) return;

        lock (_writeLock)
        {
            if (!_atLineStart) _out.WriteLine();
            _out.Write(lines);
            _out.Flush();
            _atLineStart = lines[^1] == '\n';
            _currentLine = string.Empty;
        }
    }

    public string? ReadLine()
    {
        var line = _useLineEditor ? ReadEditedLine() : _in.ReadLine();

        // The user's Enter (or the REPL's own line break at end of input) ends the prompt line.
        lock (_writeLock)
        {
            _atLineStart = true;
            _currentLine = string.Empty;
        }

        return line;
    }

    public IDisposable RegisterTurnCancellation(CancellationTokenSource cts)
    {
        lock (_cancellationLock)
        {
            _activeCts = cts;
        }

        return new TurnCancellationScope(this);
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
    ///     editor as a key while it reads; on an empty line it exits with code 1, as Ctrl+C at the prompt always has.
    ///     Bracketed paste, when taken, is on only during the read: it is switched off before that exit. A submitted line
    ///     joins the history the next read recalls, unless it is blank or equal to the last entry.
    /// </summary>
    private string? ReadEditedLine()
    {
        string prompt;
        lock (_writeLock)
        {
            prompt = _currentLine;
        }

        var treatControlCAsInput = false;
        if (_isRealConsole)
            try
            {
                treatControlCAsInput = Console.TreatControlCAsInput;
                Console.TreatControlCAsInput = true;
            }
            catch
            {
            }

        // The external editor runs with the terminal as it is outside a read: bracketed paste off and Ctrl+C a signal.
        var editorHook = Editor;
        if (editorHook != null)
        {
            var hook = editorHook;
            editorHook = text =>
            {
                if (_pasteModeOn)
                {
                    WriteEditorOutput(PasteModeOff);
                    _pasteModeOn = false;
                }

                if (_isRealConsole)
                    try
                    {
                        Console.TreatControlCAsInput = treatControlCAsInput;
                    }
                    catch
                    {
                    }

                try
                {
                    return hook(text);
                }
                finally
                {
                    if (_isRealConsole)
                        try
                        {
                            Console.TreatControlCAsInput = true;
                        }
                        catch
                        {
                        }

                    if (_keyAvailable != null)
                    {
                        _pasteModeOn = true;
                        WriteEditorOutput(PasteModeOn);
                    }
                }
            };
        }

        var editor = new LineEditor(_readKey ?? (() => Console.ReadKey(true)), WriteEditorOutput, () => Width,
            Suggestions, _keyAvailable, _history, Rotate, editorHook);

        (LineEditorOutcome Outcome, string? Line) result;
        try
        {
            if (_keyAvailable != null)
            {
                _pasteModeOn = true;
                WriteEditorOutput(PasteModeOn);
            }

            result = editor.ReadLine(prompt);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // The terminal went away (stdin closed, hang-up): end of input, as for a plain read.
            return null;
        }
        finally
        {
            if (_pasteModeOn)
            {
                try
                {
                    WriteEditorOutput(PasteModeOff);
                }
                catch (IOException)
                {
                }

                _pasteModeOn = false;
            }

            if (_isRealConsole)
                try
                {
                    Console.TreatControlCAsInput = treatControlCAsInput;
                }
                catch
                {
                }
        }

        if (result.Outcome == LineEditorOutcome.Interrupted) _onExit(1);
        if (result is (LineEditorOutcome.Submitted, { } line) && !string.IsNullOrWhiteSpace(line)
                                                              && (_history.Count == 0 || _history[^1] != line))
            _history.Add(line);

        return result.Line;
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
        if (!_pasteModeOn) return;
        var locked = Monitor.TryEnter(_writeLock, TimeSpan.FromMilliseconds(200));
        try
        {
            _out.Write(PasteModeOff);
            _out.Flush();
            _pasteModeOn = false;
        }
        catch
        {
            // The terminal is gone; there is nothing left to restore.
        }
        finally
        {
            if (locked) Monitor.Exit(_writeLock);
        }
    }

    private void UnregisterTurnCancellation()
    {
        lock (_cancellationLock)
        {
            _activeCts = null;
        }
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        HandleCancelKey(e);
    }

    public void HandleCancelKey(ConsoleCancelEventArgs? e = null)
    {
        lock (_cancellationLock)
        {
            if (_activeCts != null && !_activeCts.IsCancellationRequested)
            {
                // First Ctrl+C: Cancel current turn through the cancellation token (AC)
                if (e != null) e.Cancel = true;
                try
                {
                    _activeCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            else
            {
                // Second Ctrl+C: Exit with code 1 (AC)
                if (e != null) e.Cancel = false;
                _onExit(1);
            }
        }
    }

    private sealed class TurnCancellationScope : IDisposable
    {
        private readonly ConsoleTerminal _terminal;
        private bool _disposed;

        public TurnCancellationScope(ConsoleTerminal terminal)
        {
            _terminal = terminal;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                _terminal.UnregisterTurnCancellation();
            }
        }
    }
}