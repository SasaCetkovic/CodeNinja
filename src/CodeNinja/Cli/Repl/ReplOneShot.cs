using System.Globalization;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    private int HandoffPercent => _settings.Context?.HandoffPercent ?? ContextSettings.DefaultHandoffPercent;

    public async Task<int> RunOneShotAsync(string prompt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        using var logScope = _logger.BeginScope(_logContext);
        var trimmedPrompt = prompt.Trim();

        DecideInteractiveRunners(interactiveRepl: false);

        // Usage errors must not start a JSONL stream.
        if (!TryReadOneShotGoal(trimmedPrompt, out var goal, out var goalError))
        {
            _terminal.WriteError(goalError);

            return 2;
        }

        var jsonLines = JsonLines;

        if (jsonLines == null)
        {
            return await RunOneShotCoreAsync(trimmedPrompt, goal, null, null, cancellationToken);
        }

        jsonLines.Start(Session.SessionId, CurrentProfileName, Mode);
        Action<ToolCallStarted> onStarted = call => jsonLines.ToolCallStarted(call);
        Action<ToolCallCompleted> onCompleted = call => jsonLines.ToolCallCompleted(call);
        var invoker = ToolInvoker;
        invoker.CallStarted += onStarted;
        invoker.CallCompleted += onCompleted;

        // A handoff binds a fresh session with its own tool invoker; the stream moves to it.
        void FollowToolInvoker()
        {
            invoker.CallStarted -= onStarted;
            invoker.CallCompleted -= onCompleted;
            invoker = ToolInvoker;
            invoker.CallStarted += onStarted;
            invoker.CallCompleted += onCompleted;
        }

        try
        {
            return await RunOneShotCoreAsync(trimmedPrompt, goal, jsonLines, FollowToolInvoker, cancellationToken);
        }
        catch (Exception ex)
        {
            // Even when an exception escapes, a JSONL stream must end with exactly one result or error.
            var canceled = ex is OperationCanceledException;
            jsonLines.Error(canceled ? "Turn canceled." : ex.Message, canceled);

            throw;
        }
        finally
        {
            invoker.CallStarted -= onStarted;
            invoker.CallCompleted -= onCompleted;
        }
    }

    private async Task<int> RunOneShotCoreAsync(
        string trimmedPrompt,
        string? goalCondition,
        JsonLinesOutput? jsonLines,
        Action? onSessionSwitched,
        CancellationToken cancellationToken)
    {
        using (var activity = _terminal.BeginActivity())
        {
            await EnsureSessionStartAsync("startup", cancellationToken);

            var prompt = trimmedPrompt;
            if (goalCondition != null)
            {
                SetGoal(goalCondition);
                prompt = goalCondition;
            }

            using var checkpoints = await BeginCheckpointsAsync(cancellationToken);
            var promptHookResult = await RunUserPromptSubmitHookAsync(prompt, cancellationToken);
            if (promptHookResult.IsBlocked)
            {
                jsonLines?.Error(PromptBlockReason(promptHookResult), canceled: false);

                return 1;
            }

            var skillHint = await SkillHintAsync(prompt, cancellationToken);
            var contextBlocks = PrepareTurnContextBlocks(promptHookResult, GoalDirectiveBlock(goalCondition), skillHint);

            var maxHandoffs = _settings.Context?.MaxHandoffs ?? ContextSettings.DefaultMaxHandoffs;
            var run = new OneShotRun(jsonLines, onSessionSwitched, maxHandoffs)
            {
                Prompt = prompt,
                ContextBlocks = contextBlocks,
                Provenance = goalCondition == null ? null : PromptProvenance.FromEditor(trimmedPrompt)
            };
            TurnResult? result;

            _handOffAfterRound = () => !_settings.Restricted && run.Handoffs < run.MaxHandoffs && IsOverHandoffPercent();

            BeginRootRun();
            try
            {
                result = await RunOneShotTurnsAsync(run, cancellationToken);
            }
            finally
            {
                _handOffAfterRound = null;
                EndRootRun();
            }

            // Early failure already closed the stream, so don't emit another error.
            if (result == null)
            {
                return 1;
            }

            // Child events must precede the final answer.
            if (await WaitForChildWakeRunsAsync())
            {
                _terminal.WriteError("Turn canceled.");
                EndOneShotRun(run, "the turn was canceled", "Turn canceled.", canceled: true);

                return 1;
            }

            await CompleteCheckpointAsync(result, cancellationToken);
            activity.Dispose();

            return FinishOneShotRun(run, result);
        }
    }

    private async Task<TurnResult?> RunOneShotTurnsAsync(OneShotRun run, CancellationToken cancellationToken)
    {
        while (true)
        {
            var result = await RootTurnLoop(_handOffAfterRound).RunTurnAsync(run.Prompt, _currentPrefix, cancellationToken, run.ContextBlocks,
                provenance: run.Provenance);
            result = await HandleStopHooksAsync(result, cancellationToken);

            var tooLong = !result.IsSuccess && !result.IsCanceled && ContextOverflow.IsContextTooLong(result.Error);

            if (!result.IsHandedOff && !tooLong)
            {
                if (!await ContinueTowardGoalAsync(run, result, cancellationToken))
                {
                    return result;
                }
            }
            else if (!await HandOffOneShotAsync(run, result, tooLong, cancellationToken))
            {
                return null;
            }
        }
    }

    private async Task<bool> ContinueTowardGoalAsync(OneShotRun run, TurnResult result, CancellationToken cancellationToken)
    {
        if (_goal is null)
        {
            return false;
        }

        if (!result.IsSuccess)
        {
            PauseGoal(TurnPause(result));

            return false;
        }

        var goalStep = await CheckGoalAsync(result.ToolCalls, cancellationToken);
        run.LastGoalStep = goalStep;

        if (goalStep.Kind != GoalStepKind.Continue)
        {
            return false;
        }

        run.Prompt = GoalCheck.ContinuationPrompt(goalStep.Text);
        run.ContextBlocks = GoalContinuationBlocks();
        run.Provenance = PromptProvenance.Synthetic("goal-continuation");

        return true;
    }

    private async Task<bool> HandOffOneShotAsync(OneShotRun run, TurnResult result, bool tooLong, CancellationToken cancellationToken)
    {
        // Only a too-long rejection gets here without an available handoff: the threshold no longer stops a turn there.
        var cause = tooLong ? "contextOverflow" : "contextThreshold";
        if (_settings.Restricted || run.Handoffs >= run.MaxHandoffs)
        {
            _logger.Recovery(cause, run.Handoffs + 1, _settings.Restricted ? "restricted" : run.MaxHandoffs == 0 ? "disabled" : "exhausted");
            var message = _settings.Restricted
                ? "Context too long. Handoff requires project trust."
                : string.Create(CultureInfo.InvariantCulture, $"the run reached context.maxHandoffs ({run.MaxHandoffs}) and cannot hand off again");

            _terminal.WriteError("Error: " + message);
            await WaitForChildWakeRunsAsync();
            EndOneShotRun(run, TurnPause(result), message, canceled: false);

            return false;
        }

        run.Handoffs++;
        _logger.Recovery(cause, run.Handoffs, "handoff");

        if (tooLong)
        {
            // The rejected response never entered the transcript, so it gets no assistant event.
            run.JsonLines?.ResponseDiscarded();
        }

        // The notes request carries the same transcript, so it is skipped when the context is already full.
        var outcome = await AutoHandoffAsync(tooLong || IsContextFull(), run.JsonLines, cancellationToken);

        if (!outcome.Continued)
        {
            _logger.Recovery(cause, run.Handoffs, outcome.Canceled ? "canceled" : "failed");
        }

        if (outcome.Canceled)
        {
            await WaitForChildWakeRunsAsync();
            EndOneShotRun(run, "the turn was canceled", "Handoff canceled.", canceled: true);

            return false;
        }

        if (!outcome.Continued)
        {
            await WaitForChildWakeRunsAsync();
            EndOneShotRun(run, "the turn failed", outcome.Failure ?? "Handoff failed.", canceled: false);

            return false;
        }

        run.OnSessionSwitched?.Invoke();

        run.Prompt = Handoff.ContinuePrompt;
        run.ContextBlocks = PrepareTurnContextBlocks();
        run.Provenance = PromptProvenance.Synthetic("handoff-continuation");

        return true;
    }

    private void EndOneShotRun(OneShotRun run, string pause, string error, bool canceled)
    {
        if (_goal != null)
        {
            PauseGoal(pause);
        }

        run.JsonLines?.Error(error, canceled);
    }

    private int FinishOneShotRun(OneShotRun run, TurnResult result)
    {
        if (run.LastGoalStep is { Kind: GoalStepKind.Impossible or GoalStepKind.Paused } ended)
        {
            run.JsonLines?.Error(EndedGoalError(ended), ended.Canceled);

            return 1;
        }

        if (!result.IsSuccess)
        {
            run.JsonLines?.Error(result.IsCanceled ? "Turn canceled." : result.Error?.Message ?? "Turn failed.", result.IsCanceled);

            return 1;
        }

        DeliverAnswer(run.JsonLines, result.AssistantMessage?.Text ?? string.Empty);

        return 0;
    }

    private static string EndedGoalError(GoalStep ended)
    {
        return ended switch
        {
            { Kind: not GoalStepKind.Impossible } => $"goal paused: {ended.Text}",
            { Text.Length: > 0 } => $"goal impossible: {ended.Text}",
            _ => "goal impossible"
        };
    }

    private void DeliverAnswer(JsonLinesOutput? jsonLines, string answer)
    {
        if (jsonLines != null)
        {
            // The stream is the Repl's own, so its result does not depend on which terminal this is.
            jsonLines.Result(answer);
        }
        else if (_terminal is OneShotTerminal oneShotTerminal)
        {
            oneShotTerminal.DeliverFinalAnswer(answer);
        }
        else if (!string.IsNullOrEmpty(answer))
        {
            _terminal.Write(answer);
            if (!answer.EndsWith('\n'))
            {
                _terminal.WriteLine();
            }
        }
    }

    // A session can start above the threshold. Require growth to avoid handing off immediately again.
    private bool IsOverHandoffPercent()
    {
        return CurrentProfile.ContextWindow is int window and > 0 && _promptTokens.Last is long tokens &&
               tokens * 100 > (long)HandoffPercent * window && _promptTokens.First is long startingFill && tokens > startingFill;
    }

    private bool IsContextFull()
    {
        return CurrentProfile.ContextWindow is int window and > 0 && _promptTokens.Last is long tokens && tokens >= window;
    }

    private sealed class OneShotRun(JsonLinesOutput? jsonLines, Action? onSessionSwitched, int maxHandoffs)
    {
        public JsonLinesOutput? JsonLines { get; } = jsonLines;

        public Action? OnSessionSwitched { get; } = onSessionSwitched;

        public int MaxHandoffs { get; } = maxHandoffs;

        public int Handoffs { get; set; }

        public required string Prompt { get; set; }

        public required List<string> ContextBlocks { get; set; }

        public PromptProvenance? Provenance { get; set; }

        public GoalStep? LastGoalStep { get; set; }
    }
}
