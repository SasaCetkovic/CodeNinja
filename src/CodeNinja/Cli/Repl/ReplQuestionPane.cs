using CodeNinja.Config;

namespace CodeNinja.Cli;

/// <summary>
///     Question panes: when the fork of main wants the user to answer a sub-agent's question, the interactive REPL with tmux
///     panes asks the user in a pane of its own (<see cref="TmuxPanes.OpenQuestionAsync" />), running the chat pane's
///     viewer over a feed with the question, its options and the recommended default, and an inbox for the answer. A pane is
///     possible only there; the first question that needs the user while none is possible (a one-shot run, or tmux panes
///     off) logs one <c>startup-note</c>. Each chat window (each submitted prompt line, each operator post) may put
///     <c>agents.questions.maxPerWindow</c> questions to the user; a slot is taken before the pane opens and stays taken.
///     Whether a pane opens is decided, and the pane opened, inside the one-at-a-time fork section; the wait for the
///     answer runs after it. A typed option number answers with that option, any other non-blank line is the answer, and
///     no line within <c>agents.questions.timeoutMinutes</c> (restarted by every line, blank ones too) leaves the default,
///     or "decide yourself". While a pane is open, stderr gets one status line and Herdr shows <c>blocked</c> with the
///     question. A Ctrl+C or the session's end cancels the wait. Settling resolves the record, closes the pane, restores
///     Herdr, then writes <c>questionResolved</c> and the <c>question</c> diagnostic.
/// </summary>
public partial class Repl
{
    // The longest a question pane's timer can be armed for (CancelAfter's limit is about 49 days); a longer timeout waits this long.
    private static readonly TimeSpan _MaxQuestionTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    // How long one minute of agents.questions.timeoutMinutes lasts (ReplOptions.QuestionMinute).
    private readonly TimeSpan _questionMinute;

    // The question panes this REPL has opened, which number their files (Interlocked).
    private int _questionPanesOpened;

    // 1 once the startup-note about a question nobody can be asked has been logged (Interlocked).
    private int _questionNoteLogged;

    /// <summary>The <c>agents.questions.*</c> settings in effect, read at startup.</summary>
    private QuestionSettings QuestionLimits => _settings.Agents?.Questions ?? new QuestionSettings();

    /// <summary>
    ///     Inside the fork section, for a verdict that wants the user: opens a question pane when one is possible
    ///     (<c>_chatPaneOn</c>) and the asker's chat window takes one more question; otherwise, or when the pane does
    ///     not open, no pane and the <c>question</c> diagnostic's detail that says why. Never throws.
    /// </summary>
    private async Task<(OpenQuestion? Question, string? Detail)> AskUserAsync(QuestionAsker asker, long? recordId, QuestionVerdict verdict,
        CancellationToken cancellationToken)
    {
        if (!_chatPaneOn || _tmuxPanes is not { } panes)
        {
            if (Interlocked.Exchange(ref _questionNoteLogged, 1) == 0)
            {
                using var scope = _logger.BeginScope(_logContext);
                _logger.StartupNote(QuestionPane.NoPaneNote(_rootWakes));
            }

            return (null, QuestionPane.NoPaneDetail(_rootWakes));
        }

        var limits = QuestionLimits;
        if (!asker.Room.Scheduler.TryTakeQuestion(limits.EffectiveMaxPerWindow))
        {
            return (null, QuestionPane.BudgetDetail(limits.EffectiveMaxPerWindow));
        }

        var question = await OpenQuestionPaneAsync(panes, asker, recordId, verdict, limits.EffectiveTimeoutMinutes, cancellationToken);

        return question is null ? (null, QuestionPane.PaneFailedDetail) : (question, null);
    }

    /// <summary>
    ///     Opens the question pane (<c>&lt;session&gt;.question-&lt;k&gt;.pane</c> and <c>.inbox</c> in the session folder),
    ///     writes the question to its feed, starts its timer and its inbox reader, and shows it on stderr and in Herdr. Null
    ///     when it did not open; its failed tmux commands are logged in the current log scope, the asking child's.
    /// </summary>
    private async Task<OpenQuestion?> OpenQuestionPaneAsync(TmuxPanes panes, QuestionAsker asker, long? recordId, QuestionVerdict verdict,
        int timeoutMinutes, CancellationToken cancellationToken)
    {
        var number = Interlocked.Increment(ref _questionPanesOpened);
        var files = Path.Combine(_sessionFolder, $"{asker.Room.Chat.SessionId}.question-{number}");
        try
        {
            Directory.CreateDirectory(_sessionFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogTmuxFailures([new TmuxFailure("split-window", $"cannot create {_sessionFolder}: {DisplayText.OneLine(ex.Message)}")]);

            return null;
        }

        var request = new TmuxQuestionRequest(files + ".pane", files + ".inbox", QuestionPane.Title(recordId, asker.Agent));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var opening = await panes.OpenQuestionAsync(request, linked.Token);
        LogTmuxFailures(opening.Failures);
        if (opening.Pane is not { } pane)
        {
            return null;
        }

        foreach (var line in QuestionPane.FeedLines(recordId, asker.Agent, asker.Description, verdict, timeoutMinutes))
        {
            pane.WriteLine(line);
        }

        var timeout = _questionMinute * timeoutMinutes;
        var question = new OpenQuestion(pane, verdict, timeoutMinutes, timeout < _MaxQuestionTimeout ? timeout : _MaxQuestionTimeout);
        question.Start((line, token) => PollInboxAsync(pane.InboxPath, line, token), _lifetime.Token);
        OpenHerdrQuestion(question, DisplayText.Safe(DisplayText.OneLine(verdict.Text)));
        try
        {
            _toolActivity.WriteStatus(QuestionPane.StatusLine(recordId, asker.Agent));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The pane is open either way.
        }

        return question;
    }

    /// <summary>
    ///     After the fork section: waits for the user's answer in <paramref name="question" />'s pane, or its timeout, or a
    ///     cancellation (the child's token, or the session's end), then settles: the record is resolved, the pane closed
    ///     (under a token of its own, bounded by tmux's own timeouts), Herdr restored, and <c>questionResolved</c> and the
    ///     <c>question</c> diagnostic written. Returns the user's answer, or the default or "decide yourself" after the
    ///     timeout; a cancellation of the child's token rethrows, so the call returns <c>error: canceled</c>.
    /// </summary>
    private async Task<string> AnswerInPaneAsync(OpenQuestion question, QuestionAsker asker, JsonLinesOutput? jsonLines, string? callId, long? recordId,
        CancellationToken cancellationToken)
    {
        string? typed = null;
        var canceled = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            typed = await question.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        finally
        {
            await question.StopAsync();
        }

        var minutes = question.TimeoutMinutes;
        var (source, answer, result, detail) = (canceled, typed, question.Verdict.Default) switch
        {
            (true, _, _) => ("canceled", null, "error: canceled", null),
            (false, { } text, _) => ("operator", text, QuestionPane.OperatorResult(text), null),
            (false, null, { } option) => ("default", option, QuestionPane.TimeoutDefaultResult(option, minutes), QuestionPane.TimeoutDetail(minutes)),
            _ => ("none", (string?)null, QuestionPane.TimeoutDecideYourselfResult(minutes), QuestionPane.TimeoutDetail(minutes))
        };

        ResolveQuestion(asker, recordId, source, answer);
        using (var closing = new CancellationTokenSource())
        {
            LogTmuxFailures(await _tmuxPanes!.CloseQuestionAsync(question.Pane, closing.Token));
        }

        CloseHerdrQuestion(question);
        SettleQuestion(jsonLines, asker, callId, recordId, question.Verdict.Wire, source, answer, detail);
        if (canceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return result;
    }

    /// <summary>
    ///     A question pane waiting for its answer: the pane, the verdict whose options a typed number names, the timeout in
    ///     minutes (for the results' wording) and as a time span, the timer that each line restarts and the inbox reader.
    /// </summary>
    private sealed class OpenQuestion(TmuxQuestionPane pane, QuestionVerdict verdict, int timeoutMinutes, TimeSpan timeout)
    {
        // Completed with the user's answer, or null when the timer fires.
        private readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _timer = new();
        private Task _reading = Task.CompletedTask;
        private CancellationTokenSource? _stopReading;

        public TmuxQuestionPane Pane { get; } = pane;

        public QuestionVerdict Verdict { get; } = verdict;

        public int TimeoutMinutes { get; } = timeoutMinutes;

        /// <summary>Arms the timer and starts reading the inbox with <paramref name="poll" /> on the thread pool, without the caller's flow.</summary>
        public void Start(Func<Action<string>, CancellationToken, Task> poll, CancellationToken lifetime)
        {
            _timer.Token.Register(() => _answer.TrySetResult(null));
            _timer.CancelAfter(timeout);
            var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _stopReading = stop;
            using (ExecutionContext.SuppressFlow())
            {
                _reading = Task.Run(() => poll(OnLine, stop.Token), stop.Token);
            }
        }

        /// <summary>The user's answer, or null once the timeout passed without one; canceled with <paramref name="cancellationToken" />.</summary>
        public Task<string?> WaitAsync(CancellationToken cancellationToken)
        {
            return _answer.Task.WaitAsync(cancellationToken);
        }

        /// <summary>Stops the inbox reader and waits for it, then the timer. Never throws.</summary>
        public async Task StopAsync()
        {
            _answer.TrySetResult(null);
            if (_stopReading is { } stop)
            {
                await stop.CancelAsync();
                try
                {
                    await _reading;
                }
                catch (OperationCanceledException)
                {
                    // Canceled before it started.
                }

                stop.Dispose();
            }

            _timer.Dispose();
        }

        /// <summary>One line read from the inbox: it restarts the timer, and a line that is an answer settles the question.</summary>
        private void OnLine(string line)
        {
            if (_answer.Task.IsCompleted)
            {
                return;
            }

            _timer.CancelAfter(timeout);
            if (QuestionPane.Answer(line, Verdict.Options) is { } answer)
            {
                _answer.TrySetResult(answer);
            }
        }
    }
}
