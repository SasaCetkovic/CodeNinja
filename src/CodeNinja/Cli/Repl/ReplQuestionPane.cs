using System.Threading.Channels;
using CodeNinja.Agents;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    // CancelAfter rejects delays longer than about 49 days.
    private static readonly TimeSpan _MaxQuestionTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    private readonly InputEscalatePoint _inputEscalatePoint = new();
    private readonly InputReplyPoint _inputReplyPoint = new();
    private readonly TimeSpan _questionMinute;
    private readonly TimeProvider _questionTime;
    private int _questionPanesOpened;
    private int _questionNoteLogged;

    private QuestionSettings QuestionLimits => _settings.Agents?.Questions ?? new QuestionSettings();

    private async Task<(OpenQuestion? Question, string? Detail, string? Escalate)> AskUserAsync(QuestionAsker asker, long? recordId,
        QuestionVerdict verdict, ForkTurn fork, CancellationToken cancellationToken)
    {
        if (!_chatPaneOn || Viewers is not { } panes)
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
            // Keep the decision in the asking child's scope so its Jev record goes to the child's log.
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

        // Keeping the default costs no slot, but a failed pane launch still counts as an attempt.
        if (!asker.Room.Scheduler.TryTakeQuestion(limits.EffectiveMaxPerWindow))
        {
            return (null, QuestionPane.BudgetDetail(limits.EffectiveMaxPerWindow), escalate);
        }

        var question = await OpenQuestionPaneAsync(panes, asker, recordId, verdict, fork, limits.EffectiveTimeoutMinutes, cancellationToken);

        return question is null ? (null, QuestionPane.PaneFailedDetail, escalate) : (question, null, escalate);
    }

    private async Task<OpenQuestion?> OpenQuestionPaneAsync(ViewerPanes panes, QuestionAsker asker, long? recordId, QuestionVerdict verdict,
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
            LogViewerFailures([new TmuxFailure("split-window", $"cannot create {_sessionFolder}: {DisplayText.OneLine(ex.Message)}")]);

            return null;
        }

        var request = new TmuxQuestionRequest(files + ".pane", files + ".inbox", QuestionPane.Title(recordId, asker.Agent));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var opening = await panes.OpenQuestionAsync(request, linked.Token);
        LogViewerFailures(opening.Failures);
        if (opening.Pane is not { } pane)
        {
            return null;
        }

        // Don't invite follow-ups when input.reply would treat every line as an answer.
        var followUps = _decisions.CanAsk(_inputReplyPoint);
        foreach (var line in QuestionPane.FeedLines(recordId, asker.Agent, asker.Description, verdict, timeoutMinutes, followUps))
        {
            pane.WriteLine(line);
        }

        var timeout = _questionMinute * timeoutMinutes;
        var question = new OpenQuestion(pane, verdict, fork, timeoutMinutes,
            timeout < _MaxQuestionTimeout ? timeout : _MaxQuestionTimeout, _questionTime);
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

    private async Task<string> AnswerInPaneAsync(OpenQuestion question, QuestionAsker asker, JsonLinesOutput? jsonLines, string? callId, long? recordId,
        string? escalate, CancellationToken cancellationToken)
    {
        string? typed = null;
        var canceled = false;
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token))
        {
            try
            {
                question.Converse((lines, token) => ConverseAsync(question, asker, recordId, jsonLines, lines, token), linked.Token);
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
        // Closing must survive child cancellation; tmux has its own timeouts.
        using (var closing = new CancellationTokenSource())
        {
            LogViewerFailures(await Viewers!.CloseQuestionAsync(question.Pane, closing.Token));
        }

        CloseHerdrQuestion(question);
        SettleQuestion(jsonLines, asker, callId, recordId, question.Verdict.Wire, escalate, source, question.FollowUps, answer, detail);
        if (canceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return result;
    }

    private async Task ConverseAsync(OpenQuestion question, QuestionAsker asker, long? recordId, JsonLinesOutput? jsonLines, ChannelReader<string> lines,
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
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // SendForkAsync can reject a successful provider response. Never log arbitrary provider messages.
                var detail = ex is InvalidOperationException { Message: _ForkToolRejected }
                    ? "tool call rejected" : ex.GetType().Name;
                LogChat("questionFollowUpFailed", asker.Agent, recordId, detail);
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

    // Fork exchanges never enter main's transcript, so follow-ups need the original question and replies.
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

            return await SendForkAsync(asker.ChildSessionId, messages, jsonLines, cancellationToken);
        }
        finally
        {
            _questionForks.Release();
        }
    }

    private sealed class OpenQuestion(TmuxQuestionPane pane, QuestionVerdict verdict, ForkTurn fork, int timeoutMinutes,
        TimeSpan timeout, TimeProvider clock)
    {
        private readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private readonly CancellationTokenSource _timer = new(Timeout.InfiniteTimeSpan, clock);
        private Task _reading = Task.CompletedTask;
        private CancellationTokenSource? _stopReading;
        private Task _conversing = Task.CompletedTask;
        private CancellationTokenSource? _stopConversing;

        public TmuxQuestionPane Pane { get; } = pane;

        public QuestionVerdict Verdict { get; } = verdict;

        public ForkTurn Fork { get; } = fork;

        public int TimeoutMinutes { get; } = timeoutMinutes;

        // The conversation owns this state until StopAsync completes.
        public List<InputReplyExchange> Exchange { get; } = [];

        public int FollowUps { get; set; }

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

        public void Converse(Func<ChannelReader<string>, CancellationToken, Task> converse, CancellationToken cancellationToken)
        {
            var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _stopConversing = stop;
            _conversing = converse(_lines.Reader, stop.Token);
        }

        public Task<string?> WaitAsync(CancellationToken cancellationToken)
        {
            return _answer.Task.WaitAsync(cancellationToken);
        }

        public void Answer(string line)
        {
            _answer.TrySetResult(line.Trim());
        }

        public void RestartTimer()
        {
            if (!_answer.Task.IsCompleted)
            {
                _timer.CancelAfter(timeout);
            }
        }

        // Both tasks can reset the timer, so wait for them before disposing it.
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
                    // A late failure must not replace the settled answer or timeout.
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
                    // Task.Run can be canceled before the reader starts.
                }

                stop.Dispose();
            }

            _timer.Dispose();
        }

        // An explicit choice must not wait behind a follow-up request.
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
