namespace CodeNinja.Cli;

public partial class ConsoleTerminal
{
    private const string _SteerPrompt = "steer> ";
    private const string _QueuePrompt = "queue> ";
    private const int _MidTurnPollMs = 20;

    /// <inheritdoc />
    public IAsyncDisposable BeginMidTurnInput(Action<MidTurnInput> onInput) => BeginMidTurnInput(onInput, null);

    public IAsyncDisposable BeginMidTurnInput(Action<MidTurnInput> onInput, Func<MidTurnInput?>? withdraw)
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
                RunMidTurnInputLoop(onInput, withdraw, stop.Token);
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

    private void RunMidTurnInputLoop(Action<MidTurnInput> onInput, Func<MidTurnInput?>? withdraw, CancellationToken stop)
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

            if (LineEditor.IsRecallKey(firstKey) && withdraw != null)
            {
                if (withdraw() is { } recalled)
                {
                    ComposeMidTurnLine(recalled.Kind, recalled.Text, onInput, withdraw, stop);
                }
                else
                {
                    WriteToolActivity("No pending input to recall.\n");
                }
            }
            else if (TryStartMidTurnCompose(firstKey, out var kind, out var initialText))
            {
                ComposeMidTurnLine(kind, initialText, onInput, withdraw, stop);
            }
        }
    }

    // Accidental presses of Enter or a navigation key shouldn't interrupt streaming output.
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

    private void ComposeMidTurnLine(MidTurnInputKind initialKind, string initialText, Action<MidTurnInput> onInput,
        Func<MidTurnInput?>? withdraw, CancellationToken stop)
    {
        var currentKind = initialKind;
        static string PromptFor(MidTurnInputKind kind) => kind == MidTurnInputKind.Steer ? _SteerPrompt : _QueuePrompt;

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
            height: _isRealConsole ? EditorHeight : null)
        {
            RecallInput = withdraw is null ? null : () =>
            {
                if (withdraw() is not { } recalled)
                {
                    return null;
                }

                currentKind = recalled.Kind;

                return (recalled.Text, PromptFor(currentKind));
            }
        };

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
            // Only a prompt can resume this edit. Never enqueue it for delivery, even after a successful turn.
            _promptDrafts.AddLast((result.Line, result.Cursor));

            return;
        }

        if (result is (LineEditorOutcome.Submitted, { } line) && !string.IsNullOrWhiteSpace(line))
        {
            // Queue the original text. Only delivery adds it to history.
            try
            {
                onInput(new MidTurnInput(currentKind, line));
            }
            catch
            {
                // Mid-turn callbacks never crash the terminal listener.
            }
        }
    }

    // Caller holds _writeLock so new output can't overtake buffered writes.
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
