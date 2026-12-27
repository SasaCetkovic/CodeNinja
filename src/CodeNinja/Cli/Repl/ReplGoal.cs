using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    private const string _OneShotGoalUsage = "Usage: codeninja -p \"/goal <condition>\"";

    private const int _GoalStallTurns = 3;

    private GoalState? _goal;

    // Queue the condition separately so RunAsync never interprets it as a slash command.
    private (string Condition, string Input)? _goalDirective;

    private AchievedGoal? _lastAchievedGoal;

    private Task<bool> GoalCommand(CommandInput input)
    {
        var argument = input.Argument;
        if (argument.Length == 0)
        {
            ShowGoal();
        }
        else if (GoalCheck.IsClearWord(argument))
        {
            ClearGoal();
        }
        else if (GoalTooLong(argument) is { } tooLong)
        {
            _terminal.WriteLine(tooLong);
        }
        else
        {
            SetGoal(argument);
            _terminal.WriteLine($"Goal set: {DisplayText.Safe(argument)}");
            _goalDirective = (argument, input.Input);
        }

        return _continue;
    }

    private static string? GoalTooLong(string condition)
    {
        return condition.Length > GoalCheck.MaxConditionLength
            ? $"Goal condition too long: {condition.Length} characters (limit {GoalCheck.MaxConditionLength})."
            : null;
    }

    // A non-goal prompt is valid one-shot input, even if it starts with another slash command.
    private static bool TryReadOneShotGoal(string prompt, out string? condition, [NotNullWhen(false)] out string? error)
    {
        condition = null;
        error = null;
        var word = CommandWord(prompt);

        if (!string.Equals(word, "/goal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var argument = prompt[word.Length..].Trim();
        error = argument.Length == 0 || GoalCheck.IsClearWord(argument) ? _OneShotGoalUsage : GoalTooLong(argument);
        condition = error == null ? argument : null;

        return error == null;
    }

    private void SetGoal(string condition)
    {
        _goal = new GoalState(condition);
        RecordGoalEvent(condition, null);
    }

    private void ClearGoal()
    {
        if (_goal is not { } goal)
        {
            _terminal.WriteLine("No goal set");
            return;
        }

        EndGoal("cleared");
        _terminal.WriteLine($"Goal cleared: {DisplayText.Safe(goal.Condition)}");
    }

    private void EndGoal(string outcome)
    {
        _goal = null;
        RecordGoalEvent(null, outcome);
    }

    // The session file permits goal events only between exchange units.
    private void RecordGoalEvent(string? condition, string? outcome)
    {
        try
        {
            _store.AppendGoalEvent(condition, outcome);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot record goal in {_store.FilePath}: {ex.Message}");
        }
    }

    private void ShowGoal()
    {
        if (_goal is { } goal)
        {
            _terminal.WriteLine($"Goal: {DisplayText.Safe(goal.Condition)}");
            _terminal.WriteLine($"Running for {GoalCheck.FormatElapsed(goal.Elapsed)}, {GoalCheck.Turns(goal.Checks)} checked");
            _terminal.WriteLine(goal.LastReason switch
            {
                null => "Last check: none yet",
                "" => "Last check: no reason given",
                var reason => $"Last check: {DisplayText.Safe(reason)}"
            });
        }
        else if (_lastAchievedGoal is { } achieved)
        {
            _terminal.WriteLine($"No goal set. Last achieved: {DisplayText.Safe(achieved.Condition)} ({GoalCheck.Turns(achieved.Turns)}, {GoalCheck.FormatElapsed(achieved.Elapsed)})");
        }
        else
        {
            _terminal.WriteLine("No goal set. Usage: /goal <condition>, /goal clear");
        }
    }

    private (string Condition, string Input)? TakeGoalDirective()
    {
        var directive = _goalDirective;
        _goalDirective = null;

        return directive;
    }

    private static string? GoalDirectiveBlock(string? directive)
    {
        return directive == null ? null : GoalCheck.ContextBlock(directive);
    }

    // The last achieved goal and any queued directive belong to the session we left.
    private void RestoreGoal(string? condition)
    {
        _goal = string.IsNullOrWhiteSpace(condition) ? null : new GoalState(condition);
        _lastAchievedGoal = null;
        _goalDirective = null;
    }

    private void ShowRestoredGoal()
    {
        if (_goal is { } goal)
        {
            _terminal.WriteLine($"Goal restored: {DisplayText.Safe(goal.Condition)}");
        }
    }

    private void AppendCarriedGoal(SessionStore store)
    {
        if (_goal is { } goal)
        {
            store.AppendGoalEvent(goal.Condition, null);
        }
    }

    // The user may clear or replace the goal between handoff and the first prompt.
    // A replacement's directive already includes its goal block.
    private string? CarriedGoalBlock(string? extraBlock)
    {
        if (_goal is not { } goal)
        {
            return null;
        }

        var block = GoalCheck.ContextBlock(goal.Condition);

        return block == extraBlock ? null : block;
    }

    // A continuation may finish without writing a plan. The offer still needs the latest plan path.
    private async Task<TurnResult> PursueGoalAsync(TurnResult result, CancellationToken cancellationToken)
    {
        if (_goal is null)
        {
            return result;
        }

        var planPath = result.PlanPath;
        while (true)
        {
            if (!result.IsSuccess)
            {
                PauseGoal(TurnPause(result));
                break;
            }

            var step = await CheckGoalAsync(result.ToolCalls, cancellationToken);

            if (step.Kind != GoalStepKind.Continue)
            {
                // A successful root turn alone must not release commands queued during an unfulfilled goal.
                if (step.Kind != GoalStepKind.Achieved)
                {
                    _midTurn.SaveDrafts();
                }

                break;
            }

            result = await RunRootTurnAsync(GoalCheck.ContinuationPrompt(step.Text), GoalContinuationBlocks(), handOffAfterRound: _handOffAfterRound,
                cancellationToken: cancellationToken, provenance: PromptProvenance.Synthetic("goal-continuation"));
            result = await HandleStopHooksAsync(result, cancellationToken);
            if (result.PlanPath != null)
            {
                planPath = result.PlanPath;
            }
        }

        return result with { PlanPath = planPath };
    }

    // A continuation is synthetic, so UserPromptSubmit and skill hints don't apply.
    private List<string> GoalContinuationBlocks()
    {
        var blocks = BeginTurn().ToList();
        blocks.Add(GoalCheck.ContextBlock(_goal!.Condition));

        return blocks;
    }

    private static string TurnPause(TurnResult result)
    {
        return result.IsCanceled ? "the turn was canceled" : "the turn failed";
    }

    // A check judges the existing conversation. It must not run tools or add its own exchange to the transcript.
    private async Task<GoalStep> CheckGoalAsync(int toolCalls, CancellationToken cancellationToken)
    {
        var goal = _goal!;
        List<ChatMessage> messages =
        [
            with(capacity: Session.Transcript.Count + 2),
            _currentPrefix,
            .. Session.Transcript,
            new ChatMessage(ChatRole.User, GoalCheck.CheckPrompt(goal.Condition, goal.Checks + 1, goal.Elapsed))
        ];

        var options = new ChatOptions { Tools = Tools.ToList(), ToolMode = ChatToolMode.None };

        // Not disposed: disposing a delegating client disposes the provider it wraps, which the REPL owns.
        var client = WithRootHistory(_providerPipelines.Diagnostics(_provider, record => RecordRootUsage(record, "goal")));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ChatResponse response;
        try
        {
            using (_terminal.RegisterTurnCancellation(cts))
            {
                response = await client.GetResponseAsync(messages, options, cts.Token);
            }

            cts.Token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return cts.IsCancellationRequested
                ? PauseGoal("the goal check was canceled", canceled: true)
                : PauseGoal($"the goal check failed: {ContextOverflow.FailureMessage(ex)}");
        }

        if (GoalCheck.ParseVerdict(response.Text) is not { } verdict)
        {
            return PauseGoal("the goal check gave no verdict");
        }

        goal.Checks++;
        goal.LastReason = verdict.Reason;
        goal.TurnsWithoutToolCalls = toolCalls == 0 ? goal.TurnsWithoutToolCalls + 1 : 0;
        JsonLines?.Goal(verdict.Wire, verdict.Reason, goal.Checks);

        var elapsed = GoalCheck.FormatElapsed(goal.Elapsed);
        var reason = verdict.Reason.Length > 0 ? ": " + DisplayText.Safe(verdict.Reason) : string.Empty;
        switch (verdict.Kind)
        {
            case GoalVerdictKind.Met:
                _terminal.WriteError($"◎ goal achieved after {GoalCheck.Turns(goal.Checks)} ({elapsed}){reason}");
                _lastAchievedGoal = new AchievedGoal(goal.Condition, goal.Checks, goal.Elapsed);
                EndGoal("achieved");

                return new GoalStep(GoalStepKind.Achieved, verdict.Reason);
            case GoalVerdictKind.Impossible:
                _terminal.WriteError($"◎ goal impossible after {GoalCheck.Turns(goal.Checks)} ({elapsed}){reason}");
                EndGoal("impossible");

                return new GoalStep(GoalStepKind.Impossible, verdict.Reason);
            default:
                _terminal.WriteError($"◎ goal not met (turn {goal.Checks}, {elapsed}){reason}");

                return goal.TurnsWithoutToolCalls >= _GoalStallTurns
                    ? PauseGoal($"{_GoalStallTurns} turns in a row made no tool call")
                    : new GoalStep(GoalStepKind.Continue, verdict.Reason);
        }
    }

    private GoalStep PauseGoal(string why, bool canceled = false)
    {
        _terminal.WriteError($"◎ goal paused: {DisplayText.Safe(why)}; the goal stays set");

        return new GoalStep(GoalStepKind.Paused, why, canceled);
    }

    private enum GoalStepKind
    {
        Continue,
        Achieved,
        Impossible,
        Paused
    }

    private readonly record struct GoalStep(GoalStepKind Kind, string Text, bool Canceled = false);

    private sealed class GoalState(string condition)
    {
        private readonly long _started = Stopwatch.GetTimestamp();

        public string Condition { get; } = condition;

        public int Checks { get; set; }

        public string? LastReason { get; set; }

        public int TurnsWithoutToolCalls { get; set; }

        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_started);
    }

    private sealed record AchievedGoal(string Condition, int Turns, TimeSpan Elapsed);
}
