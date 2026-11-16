using System.Threading.Channels;
using CodeNinja.Agents;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     Question panes: when the fork of main wants the user to answer a sub-agent's question, the interactive REPL with tmux
///     panes asks the user in a pane of its own (<see cref="TmuxPanes.OpenQuestionAsync" />), running the chat pane's
///     viewer over a feed with the question, its options and the recommended default, and an inbox for the answer. A pane is
///     possible only there; the first question that needs the user while none is possible (a one-shot run, or tmux panes
///     off) logs one <c>startup-note</c>. Each chat window (each submitted prompt line, each operator post) may put
///     <c>agents.questions.maxPerWindow</c> questions to the user; a slot is taken before the pane opens and stays taken.
///     Before that, a question with a recommended default goes to <c>input.escalate</c> (AD-10), which may keep the default
///     without asking; that takes no slot. Whether a pane opens is decided, and the pane opened, inside the one-at-a-time
///     fork section; the wait for the answer runs after it. A typed option number answers with that option at once; any
///     other non-blank line goes, in the order typed, to <c>input.reply</c>, which tells an answer from a follow-up: an
///     answer settles the question, and a follow-up gets one more fork request whose reply is written to the pane while the
///     question stays open. No line within <c>agents.questions.timeoutMinutes</c> (restarted by every line, blank ones too,
///     and by each reply written) leaves the default, or "decide yourself". While a pane is open, stderr gets one status
///     line and Herdr shows <c>blocked</c> with the question. A Ctrl+C or the session's end cancels the wait and any
///     judgment or follow-up in flight. Settling resolves the record, closes the pane, restores Herdr, then writes
///     <c>questionResolved</c> and the <c>question</c> diagnostic.
/// </summary>
public partial class Repl
{
    // The longest a question pane's timer can be armed for (CancelAfter's limit is about 49 days); a longer timeout waits this long.
    private static readonly TimeSpan _MaxQuestionTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    // The sub-agent question decision points: whether a question needs the user, and whether a pane line answers it.
    private readonly InputEscalatePoint _inputEscalatePoint = new();
    private readonly InputReplyPoint _inputReplyPoint = new();

    // How long one minute of agents.questions.timeoutMinutes lasts (ReplOptions.QuestionMinute).
    private readonly TimeSpan _questionMinute;

    // The question panes this REPL has opened, which number their files (Interlocked).
    private int _questionPanesOpened;

    // 1 once the startup-note about a question nobody can be asked has been logged (Interlocked).
    private int _questionNoteLogged;

    /// <summary>The <c>agents.questions.*</c> settings in effect, read at startup.</summary>
    private QuestionSettings QuestionLimits => _settings.Agents?.Questions ?? new QuestionSettings();

    /// <summary>
    ///     Inside the fork section, for a verdict that wants the user: when a pane is possible (<c>_chatPaneOn</c>) and the
    ///     asker's chat window has a question left (checked without taking it), a verdict with a recommended default first
    ///     goes to <c>input.escalate</c>, whose confident <c>keepDefault</c> opens no pane and takes no slot; otherwise a
    ///     slot is taken and the question pane opened. Returns the pane, or none with the <c>question</c> diagnostic's
    ///     detail that says why, and what <c>input.escalate</c> decided (null when it was not consulted or the cancellation
    ///     came during it). A cancellation of
    ///     <paramref name="cancellationToken" /> during the decision is no pane; nothing else throws.
    /// </summary>
    private async Task<(OpenQuestion? Question, string? Detail, string? Escalate)> AskUserAsync(QuestionAsker asker, long? recordId,
        QuestionVerdict verdict, ForkTurn fork, CancellationToken cancellationToken)
    {
        if (!_chatPaneOn || _tmuxPanes is not { } panes)
        {
            if (Interlocked.Exchange(ref _questionNoteLogged, 1) == 0)
            {
                using var scope = _logger.BeginScope(_logContext);
                _logger.StartupNote(QuestionPane.NoPaneNote(_rootWakes));
            }

            return (null, QuestionPane.NoPaneDetail(_rootWakes), null);
        }

        var limits = QuestionLimits;
        if (!asker.Room.Scheduler.HasQuestionLeft(limits.EffectiveMaxPerWindow))
        {
            return (null, QuestionPane.BudgetDetail(limits.EffectiveMaxPerWindow), null);
        }

        string? escalate = null;
        if (verdict.Default is { } option)
        {
            // In the asking child's flow, so its jev record lands in the child's log.
            try
            {
                var input = new InputEscalateInput(asker.Description, asker.Mode, verdict.Text, verdict.Options, option);
                escalate = (await _decisions.RunAsync(_inputEscalatePoint, input, cancellationToken)).Value;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (null, null, null);
            }

            if (escalate == InputEscalatePoint.KeepDefault)
            {
                return (null, QuestionPane.EscalateDetail, escalate);
            }
        }

        if (!asker.Room.Scheduler.TryTakeQuestion(limits.EffectiveMaxPerWindow))
        {
            return (null, QuestionPane.BudgetDetail(limits.EffectiveMaxPerWindow), escalate);
        }

        var question = await OpenQuestionPaneAsync(panes, asker, recordId, verdict, fork, limits.EffectiveTimeoutMinutes, cancellationToken);

        return question is null ? (null, QuestionPane.PaneFailedDetail, escalate) : (question, null, escalate);
    }

    /// <summary>
    ///     Opens the question pane (<c>&lt;session&gt;.question-&lt;k&gt;.pane</c> and <c>.inbox</c> in the session folder),
    ///     writes the question to its feed (saying main can be asked about it while <c>input.reply</c> can ask), starts its
    ///     timer and its inbox reader, and shows it on stderr and in Herdr. Null when it did not open; its failed tmux
    ///     commands are logged in the current log scope, the asking child's.
    /// </summary>
    private async Task<OpenQuestion?> OpenQuestionPaneAsync(TmuxPanes panes, QuestionAsker asker, long? recordId, QuestionVerdict verdict,
        ForkTurn fork, int timeoutMinutes, CancellationToken cancellationToken)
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

        // Only when input.reply would ask now: otherwise every line falls back to the answer, and the pane must not invite a question.
        var followUps = _decisions.CanAsk(_inputReplyPoint);
        foreach (var line in QuestionPane.FeedLines(recordId, asker.Agent, asker.Description, verdict, timeoutMinutes, followUps))
        {
            pane.WriteLine(line);
        }

        var timeout = _questionMinute * timeoutMinutes;
        var question = new OpenQuestion(pane, verdict, fork, timeoutMinutes, timeout < _MaxQuestionTimeout ? timeout : _MaxQuestionTimeout);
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
    ///     After the fork section: converses in <paramref name="question" />'s pane (<see cref="ConverseAsync" />, in the
    ///     asking child's flow) until the user's answer, its timeout, or a cancellation (the child's token, or the session's
    ///     end), then settles: the conversation and the inbox reader are stopped, the record is resolved, the pane closed
    ///     (under a token of its own, bounded by tmux's own timeouts), Herdr restored, and <c>questionResolved</c> and the
    ///     <c>question</c> diagnostic written, with <paramref name="escalate" /> and the follow-ups. Returns the user's
    ///     answer, or the default or "decide yourself" after the timeout; a cancellation of the child's token rethrows, so
    ///     the call returns <c>error: canceled</c>.
    /// </summary>
    private async Task<string> AnswerInPaneAsync(OpenQuestion question, QuestionAsker asker, JsonLinesOutput? jsonLines, string? callId, long? recordId,
        string? escalate, CancellationToken cancellationToken)
    {
        string? typed = null;
        var canceled = false;
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token))
        {
            try
            {
                question.Converse((lines, token) => ConverseAsync(question, asker, jsonLines, lines, token), linked.Token);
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
        SettleQuestion(jsonLines, asker, callId, recordId, question.Verdict.Wire, escalate, source, question.FollowUps, answer, detail);
        if (canceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return result;
    }

    /// <summary>
    ///     The pane's lines that are not option numbers, trimmed, one at a time in the order typed, until one is the answer:
    ///     <c>input.reply</c> judges each (its fallback, <c>answer</c>, keeps story 4's rule that the line is the answer);
    ///     a follow-up gets main's reply (<see cref="RequestFollowUpAsync" />), or <see cref="QuestionPane.NoReplyLine" />,
    ///     written to the pane, after which the timer restarts and the question stays open. Canceled once the question
    ///     settles otherwise (an option number, the timeout, a Ctrl+C or the session's end).
    /// </summary>
    private async Task ConverseAsync(OpenQuestion question, QuestionAsker asker, JsonLinesOutput? jsonLines, ChannelReader<string> lines,
        CancellationToken cancellationToken)
    {
        var verdict = question.Verdict;
        await foreach (var typed in lines.ReadAllAsync(cancellationToken))
        {
            var line = typed.Trim();
            var input = new InputReplyInput(verdict.Text, verdict.Options, question.Exchange, line);
            var judged = await _decisions.RunAsync(_inputReplyPoint, input, cancellationToken);
            if (judged.Value != InputReplyPoint.FollowUp)
            {
                question.Answer(line);

                return;
            }

            question.FollowUps++;
            string? reply;
            try
            {
                reply = await RequestFollowUpAsync(asker, question, line, jsonLines, cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // A failed request is no reply; its provider record says why.
                reply = null;
            }

            reply = string.IsNullOrWhiteSpace(reply) ? null : reply.Trim();
            question.Exchange.Add(new InputReplyExchange(line, reply));
            foreach (var feedLine in reply is null ? [QuestionPane.NoReplyLine] : QuestionPane.ReplyFeedLines(reply))
            {
                question.Pane.WriteLine(feedLine);
            }

            question.RestartTimer();
        }
    }

    /// <summary>
    ///     A follow-up's fork request, in its turn among the fork requests (A3): main's current prefix and history
    ///     (<see cref="ForkHistory" />), the question's first fork message and the fork's reply verbatim, each earlier
    ///     follow-up that got a reply as a user/assistant pair, then <see cref="QuestionFork.FollowUpPrompt" /> of
    ///     <paramref name="line" />. Returns the reply text; throws when the request fails or is canceled.
    /// </summary>
    private async Task<string> RequestFollowUpAsync(QuestionAsker asker, OpenQuestion question, string line, JsonLinesOutput? jsonLines,
        CancellationToken cancellationToken)
    {
        await _questionForks.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var messages = ForkHistory();
            messages.Add(new ChatMessage(ChatRole.User, question.Fork.Prompt));
            messages.Add(new ChatMessage(ChatRole.Assistant, question.Fork.Reply));
            foreach (var earlier in question.Exchange)
            {
                if (earlier.Main is { } main)
                {
                    messages.Add(new ChatMessage(ChatRole.User, QuestionFork.FollowUpPrompt(earlier.User)));
                    messages.Add(new ChatMessage(ChatRole.Assistant, main));
                }
            }

            messages.Add(new ChatMessage(ChatRole.User, QuestionFork.FollowUpPrompt(line)));

            return await SendForkAsync(asker, messages, jsonLines, cancellationToken);
        }
        finally
        {
            _questionForks.Release();
        }
    }

    /// <summary>
    ///     A question pane waiting for its answer: the pane, the verdict whose options a typed number names, the fork turn a
    ///     follow-up repeats, the timeout in minutes (for the results' wording) and as a time span, the timer that each line
    ///     restarts, the inbox reader, the queue of lines that are not option numbers and the conversation that takes them,
    ///     with its follow-ups so far.
    /// </summary>
    private sealed class OpenQuestion(TmuxQuestionPane pane, QuestionVerdict verdict, ForkTurn fork, int timeoutMinutes, TimeSpan timeout)
    {
        // Completed with the user's answer, or null when the timer fires.
        private readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private readonly CancellationTokenSource _timer = new();
        private Task _reading = Task.CompletedTask;
        private CancellationTokenSource? _stopReading;
        private Task _conversing = Task.CompletedTask;
        private CancellationTokenSource? _stopConversing;

        public TmuxQuestionPane Pane { get; } = pane;

        public QuestionVerdict Verdict { get; } = verdict;

        public ForkTurn Fork { get; } = fork;

        public int TimeoutMinutes { get; } = timeoutMinutes;

        /// <summary>The earlier follow-ups, oldest first: each line and main's reply, null when it gave none. The conversation's own.</summary>
        public List<InputReplyExchange> Exchange { get; } = [];

        /// <summary>The lines <c>input.reply</c> judged follow-ups; read once the conversation has stopped.</summary>
        public int FollowUps { get; set; }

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

        /// <summary>
        ///     Starts <paramref name="converse" /> over the queued lines in the caller's flow, canceled with
        ///     <paramref name="cancellationToken" /> or by <see cref="StopAsync" />.
        /// </summary>
        public void Converse(Func<ChannelReader<string>, CancellationToken, Task> converse, CancellationToken cancellationToken)
        {
            var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _stopConversing = stop;
            _conversing = converse(_lines.Reader, stop.Token);
        }

        /// <summary>The user's answer, or null once the timeout passed without one; canceled with <paramref name="cancellationToken" />.</summary>
        public Task<string?> WaitAsync(CancellationToken cancellationToken)
        {
            return _answer.Task.WaitAsync(cancellationToken);
        }

        /// <summary>Settles the question with <paramref name="line" />, trimmed, as the user's answer, unless it has settled already.</summary>
        public void Answer(string line)
        {
            _answer.TrySetResult(line.Trim());
        }

        /// <summary>Restarts the timer, unless the question has settled.</summary>
        public void RestartTimer()
        {
            if (!_answer.Task.IsCompleted)
            {
                _timer.CancelAfter(timeout);
            }
        }

        /// <summary>
        ///     Stops the conversation (canceling a judgment or follow-up in flight) and the inbox reader and waits for both,
        ///     then the timer. Never throws.
        /// </summary>
        public async Task StopAsync()
        {
            _answer.TrySetResult(null);
            _lines.Writer.TryComplete();
            if (_stopConversing is { } conversing)
            {
                await conversing.CancelAsync();
                try
                {
                    await _conversing;
                }
                catch (Exception)
                {
                    // Canceled as the question settled (or failed, which leaves the question to the timer): it is over either way.
                }

                conversing.Dispose();
            }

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

        /// <summary>
        ///     One line read from the inbox: it restarts the timer; an option number settles the question at once (A8), and
        ///     any other non-blank line is queued for the conversation.
        /// </summary>
        private void OnLine(string line)
        {
            if (_answer.Task.IsCompleted)
            {
                return;
            }

            _timer.CancelAfter(timeout);
            if (QuestionPane.Option(line, Verdict.Options) is { } option)
            {
                _answer.TrySetResult(option);
            }
            else if (line.Trim().Length > 0)
            {
                _lines.Writer.TryWrite(line);
            }
        }
    }
}
