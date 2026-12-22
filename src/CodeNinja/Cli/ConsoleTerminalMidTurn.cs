namespace CodeNinja.Cli;

/// <summary>
///     Mid-turn keyboard capture on an interactive <see cref="ConsoleTerminal" />: while a root turn runs, polling
///     <c>_keyAvailable</c> lets the user start typing to compose a steer (<c>steer&gt; </c>) or press Tab to compose a
///     follow-up (<c>queue&gt; </c>) without tmux. Incoming turn output buffers while the compose row is open and flushes
///     in order as soon as the user submits (Enter), cancels (Esc / Ctrl+D), or the turn ends (preserving any half-typed
///     text as the next prompt's draft).
/// </summary>
public partial class ConsoleTerminal
{
    private const string _SteerPrompt = "steer> ";
    private const string _QueuePrompt = "queue> ";
    private const int _MidTurnPollMs = 20;

    /// <inheritdoc />
    public IAsyncDisposable BeginMidTurnInput(Action<MidTurnInput> onInput)
    {
        ArgumentNullException.ThrowIfNull(onInput);
        if (!_useLineEditor || _keyAvailable is null)
        {
            return NoOpMidTurnInputScope.Instance;
        }

        var stop = new CancellationTokenSource();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                RunMidTurnInputLoop(onInput, stop.Token);
            }
            finally
            {
                done.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = "CodeNinja.MidTurnInput"
        };
        thread.Start();

        return new MidTurnInputScope(stop, done.Task);
    }

    private void RunMidTurnInputLoop(Action<MidTurnInput> onInput, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            bool available;
            try
            {
                available = _keyAvailable!();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                return;
            }

            if (!available)
            {
                if (stop.WaitHandle.WaitOne(_MidTurnPollMs))
                {
                    return;
                }

                continue;
            }

            ConsoleKeyInfo firstKey;
            try
            {
                firstKey = (_readKey ?? (() => Console.ReadKey(intercept: true)))();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                return;
            }

            if (!TryStartMidTurnCompose(firstKey, out var kind, out var initialText))
            {
                continue;
            }

            ComposeMidTurnLine(kind, initialText, onInput, stop);
        }
    }

    /// <summary>
    ///     Starts composing on any printable character (as a steer) or on Tab / Shift+Tab (as a follow-up). Navigation keys,
    ///     bare Enter, Esc and control keys are ignored so accidental presses do not disturb streaming output.
    /// </summary>
    private static bool TryStartMidTurnCompose(ConsoleKeyInfo key, out MidTurnInputKind kind, out string initialText)
    {
        if (key.Key == ConsoleKey.Tab || key.KeyChar == '\t')
        {
            kind = MidTurnInputKind.FollowUp;
            initialText = string.Empty;

            return true;
        }

        const ConsoleModifiers altGr = ConsoleModifiers.Control | ConsoleModifiers.Alt;
        var isAltGr = (key.Modifiers & altGr) == altGr;
        if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar) && ((key.Modifiers & ConsoleModifiers.Alt) == 0 || isAltGr))
        {
            kind = MidTurnInputKind.Steer;
            initialText = key.KeyChar.ToString();

            return true;
        }

        kind = default;
        initialText = string.Empty;

        return false;
    }

    private void ComposeMidTurnLine(MidTurnInputKind initialKind, string initialText, Action<MidTurnInput> onInput, CancellationToken stop)
    {
        var currentKind = initialKind;
        static string PromptFor(MidTurnInputKind kind) => kind == MidTurnInputKind.Steer ? _SteerPrompt : _QueuePrompt;

        // Enter compose mode: start on a clean row, draw the compose prompt, and buffer incoming turn output until done.
        lock (_writeLock)
        {
            _composingMidTurn = true;
            _activity?.BeforeOutputLocked();
            if (!_atLineStart)
            {
                _out.WriteLine();
                _atLineStart = true;
                _currentLine = string.Empty;
            }

            var prompt = PromptFor(currentKind);
            _out.Write(UseColor ? TerminalStyle.StylePrompt(prompt) : prompt);
            _out.Flush();
        }

        var editor = new LineEditor(
            _readKey ?? (() => Console.ReadKey(intercept: true)),
            WriteEditorOutput,
            () => Width,
            suggestions: null,
            _keyAvailable,
            _history,
            rotate: () =>
            {
                currentKind = currentKind == MidTurnInputKind.Steer ? MidTurnInputKind.FollowUp : MidTurnInputKind.Steer;

                return PromptFor(currentKind);
            },
            stylePrompt: UseColor ? TerminalStyle.StylePrompt : null,
            height: _isRealConsole ? EditorHeight : null);

        LineEditorResult result;
        try
        {
            // Keep Console.TreatControlCAsInput untouched (false) so Ctrl+C still cancels the active turn immediately.
            SwitchPasteOn();
            result = editor.ReadLine(
                PromptFor(currentKind),
                initialText,
                initialText.Length,
                preempt: () => stop.IsCancellationRequested,
                escapeCancels: true,
                tabRotates: true,
                clearOnSubmit: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            result = new LineEditorResult(LineEditorOutcome.Canceled, null);
        }
        finally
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

            lock (_writeLock)
            {
                _composingMidTurn = false;
                _atLineStart = true;
                _currentLine = string.Empty;
                FlushBufferedOutputLocked();
                _activity?.ResetQuietTimerLocked();
            }
        }

        if (result.Outcome == LineEditorOutcome.Preempted && !string.IsNullOrEmpty(result.Line))
        {
            // Turn finished while the user was still typing: keep the text as the next prompt's draft.
            _draft = result.Line;
            _draftCursor = result.Cursor;

            return;
        }

        if (result is (LineEditorOutcome.Submitted, { } line) && !string.IsNullOrWhiteSpace(line))
        {
            AddToHistory(result);
            try
            {
                onInput(new MidTurnInput(currentKind, line.Trim()));
            }
            catch
            {
                // Mid-turn callbacks never crash the terminal listener.
            }
        }
    }

    /// <summary>Replays output buffered while composing mid-turn input. Caller holds <see cref="_writeLock" />.</summary>
    private void FlushBufferedOutputLocked()
    {
        if (_bufferedOutput.Count == 0)
        {
            return;
        }

        var pending = _bufferedOutput.ToArray();
        _bufferedOutput.Clear();
        foreach (var action in pending)
        {
            action();
        }
    }

    private sealed class MidTurnInputScope(CancellationTokenSource stop, Task done) : IAsyncDisposable
    {
        private bool _disposed;

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                stop.Cancel();
                await done.ConfigureAwait(false);
            }
            finally
            {
                stop.Dispose();
            }
        }
    }
}
