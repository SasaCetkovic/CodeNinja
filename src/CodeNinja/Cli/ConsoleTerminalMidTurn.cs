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
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                // The terminal went away.
            }
            finally
            {
                SwitchPasteOff();
                done.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = "CodeNinja.MidTurnInput"
        };
        try
        {
            // A paste may be the very first input. Leave Ctrl+C with the running turn.
            SwitchPasteOn();
            thread.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            SwitchPasteOff();
            stop.Dispose();

            return NoOpMidTurnInputScope.Instance;
        }

        return new MidTurnInputScope(stop, done.Task);
    }

    private void RunMidTurnInputLoop(Action<MidTurnInput> onInput, Func<MidTurnInput?>? withdraw, CancellationToken stop)
    {
        var currentKind = MidTurnInputKind.Steer;
        string Prompt() => currentKind == MidTurnInputKind.Steer ? _SteerPrompt : _QueuePrompt;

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

                return Prompt();
            },
            stylePrompt: UseColor ? TerminalStyle.StylePrompt : null,
            height: _isRealConsole ? EditorHeight : null)
        {
            PreemptPaste = true,
            RecallInput = withdraw is null ? null : () =>
            {
                if (withdraw() is not { } recalled)
                {
                    return null;
                }

                currentKind = recalled.Kind;

                return (recalled.Text, Prompt());
            }
        };

        FinishInterruptedPaste(editor);
        while (!stop.IsCancellationRequested)
        {
            if (!editor.TryReadMidTurnKey(out var firstKey, out var paste))
            {
                stop.WaitHandle.WaitOne(_MidTurnPollMs);
                continue;
            }

            var initialText = string.Empty;
            if (LineEditor.IsRecallKey(firstKey) && withdraw != null)
            {
                if (withdraw() is not { } recalled)
                {
                    WriteToolActivity("No pending input to recall.\n");
                    continue;
                }

                currentKind = recalled.Kind;
                initialText = recalled.Text;
            }
            else if (firstKey.Key == ConsoleKey.Tab || firstKey.KeyChar == '\t')
            {
                currentKind = MidTurnInputKind.FollowUp;
            }
            else if (paste || LineEditor.IsTyped(firstKey))
            {
                currentKind = MidTurnInputKind.Steer;
                initialText = paste ? string.Empty : firstKey.KeyChar.ToString();
            }
            else
            {
                // An idle Esc, Enter or navigation key shouldn't interrupt streaming output.
                continue;
            }

            var result = ReadMidTurnLine(editor, Prompt(), initialText, paste, stop);
            CompleteMidTurnLine(result, currentKind, onInput);
        }
    }

    private LineEditorResult ReadMidTurnLine(
        LineEditor editor,
        string prompt,
        string initialText,
        bool paste,
        CancellationToken stop)
    {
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

            _out.Write(UseColor ? TerminalStyle.StylePrompt(prompt) : prompt);
            _out.Flush();
        }

        try
        {
            return editor.ReadLine(
                prompt,
                initialText,
                initialText.Length,
                preempt: () => stop.IsCancellationRequested,
                escapeCancels: true,
                tabRotates: true,
                clearOnSubmit: true,
                startInPaste: paste);
        }
        finally
        {
            lock (_writeLock)
            {
                _composingMidTurn = false;
                _atLineStart = true;
                _currentLine = string.Empty;
                FlushBufferedOutputLocked();
                _activity?.ResetQuietTimerLocked();
            }
        }
    }

    private void CompleteMidTurnLine(LineEditorResult result, MidTurnInputKind currentKind, Action<MidTurnInput> onInput)
    {
        if (result.Outcome == LineEditorOutcome.Preempted)
        {
            // Only a prompt can resume this edit. Never enqueue it for delivery, even after a successful turn.
            if (result.UnfinishedPaste != null)
            {
                _unfinishedPaste = result;
            }
            else if (!string.IsNullOrEmpty(result.Line))
            {
                _promptDrafts.AddLast((result.Line, result.Cursor));
            }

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
