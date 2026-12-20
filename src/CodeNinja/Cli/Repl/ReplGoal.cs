using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     <c>/goal &lt;condition&gt;</c>: a session-scoped goal that keeps the session working by itself. Setting it queues the
///     condition as the next prompt (the directive). After every successful root turn while it is active, once that turn's
///     <c>Stop</c> hooks have settled and before the plan offer, one goal check request on the current profile judges the
///     condition from the conversation alone; while it is not met, a continuation turn starts with the check's reason.
///     It ends as achieved or impossible, and pauses (staying set) on a failed or canceled turn or check, a check without a
///     verdict, or three checked turns in a row without a tool call. The goal is recorded in the session file, restored by
///     a resume, carried by a handoff and dropped by <c>/clear</c>; a one-shot <c>-p "/goal &lt;condition&gt;"</c> runs
///     the loop to its end.
/// </summary>
public partial class Repl
{
    private const string _OneShotGoalUsage = "Usage: codeninja -p \"/goal <condition>\"";

    // Checked turns in a row without a tool call after which a not-met verdict pauses the goal instead of continuing.
    private const int _GoalStallTurns = 3;

    // The session's goal, or null. A resume replaces it with the resumed session's (counters reset); a handoff keeps it;
    // /clear drops it.
    private GoalState? _goal;

    // The condition /goal queued as the next prompt; RunAsync takes it at the top of its loop, never as a command.
    private (string Condition, string Input)? _goalDirective;

    // The goal achieved last since the start or the last resume or /clear, for /goal without an argument.
    private AchievedGoal? _lastAchievedGoal;

    /// <summary>
    ///     <c>/goal</c>: the status without an argument, a clear word clears the goal, and any other argument sets it (a
    ///     condition longer than <see cref="GoalCheck.MaxConditionLength" /> sets nothing) and queues the directive.
    /// </summary>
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

    /// <summary>The line for a condition over <see cref="GoalCheck.MaxConditionLength" />; null when it fits.</summary>
    private static string? GoalTooLong(string condition)
    {
        return condition.Length > GoalCheck.MaxConditionLength
            ? $"Goal condition too long: {condition.Length} characters (limit {GoalCheck.MaxConditionLength})."
            : null;
    }

    /// <summary>
    ///     The <paramref name="condition" /> of a one-shot prompt whose command word is <c>/goal</c> (any case); null for any
    ///     other prompt, which is never read as a command. False with <paramref name="error" />, the line to print for exit
    ///     code 2, when the argument is missing, a clear word or too long.
    /// </summary>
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

    /// <summary>Ends the goal and records how: <c>cleared</c>, <c>achieved</c> or <c>impossible</c>.</summary>
    private void EndGoal(string outcome)
    {
        _goal = null;
        RecordGoalEvent(null, outcome);
    }

    /// <summary>The session file's <c>goal</c> event; written between units only. A failed write prints one line.</summary>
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

    /// <summary><c>/goal</c> without an argument: the active goal, or the last one achieved since the start or resume.</summary>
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

    /// <summary>The queued directive, once: the condition to run as the next prompt, or null.</summary>
    private (string Condition, string Input)? TakeGoalDirective()
    {
        var directive = _goalDirective;
        _goalDirective = null;

        return directive;
    }

    /// <summary>The directive turn's <c>goal</c> block; null for any other prompt.</summary>
    private static string? GoalDirectiveBlock(string? directive)
    {
        return directive == null ? null : GoalCheck.ContextBlock(directive);
    }

    /// <summary>
    ///     A resume: the resumed session's active goal with its counters and timer reset, or none; the last achieved goal
    ///     and a queued directive belong to the session that was left. <c>/clear</c> passes null: its fresh session has no
    ///     goal and no last achieved goal.
    /// </summary>
    private void RestoreGoal(string? condition)
    {
        _goal = string.IsNullOrWhiteSpace(condition) ? null : new GoalState(condition);
        _lastAchievedGoal = null;
        _goalDirective = null;
    }

    /// <summary>After the <c>Resumed session …</c> line: <c>Goal restored: &lt;c&gt;</c> when the resume restored one.</summary>
    private void ShowRestoredGoal()
    {
        if (_goal is { } goal)
        {
            _terminal.WriteLine($"Goal restored: {DisplayText.Safe(goal.Condition)}");
        }
    }

    /// <summary>A fresh session started by a handoff carries the goal: its set event follows the fresh file's handoff event.</summary>
    private void AppendCarriedGoal(SessionStore store)
    {
        if (_goal is { } goal)
        {
            store.AppendGoalEvent(goal.Condition, null);
        }
    }

    /// <summary>
    ///     The <c>goal</c> block that follows the handoff block in a fresh session's first user message, so the model sees
    ///     the carried goal: the goal set when that prompt is sent, not when the session switched, so a goal cleared since
    ///     adds none. Null without a goal, or when the prompt is that goal's own directive, whose block is
    ///     <paramref name="extraBlock" /> already.
    /// </summary>
    private string? CarriedGoalBlock(string? extraBlock)
    {
        if (_goal is not { } goal)
        {
            return null;
        }

        var block = GoalCheck.ContextBlock(goal.Condition);

        return block == extraBlock ? null : block;
    }

    /// <summary>
    ///     The REPL's goal loop after a turn and its <c>Stop</c> hooks: nothing without a goal; a pause for a failed or
    ///     canceled turn; otherwise checks, and while the goal is not met runs a continuation turn and its <c>Stop</c> hooks
    ///     and checks again. The result is the last turn's, carrying the latest plan path any of the turns wrote.
    /// </summary>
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

    /// <summary>
    ///     A goal continuation's blocks, like a <c>Stop</c> continuation's: the mode block when the mode changed, then the
    ///     <c>goal</c> block. No <c>UserPromptSubmit</c> hook and no skill hint run for it.
    /// </summary>
    private List<string> GoalContinuationBlocks()
    {
        var blocks = BeginTurn().ToList();
        blocks.Add(GoalCheck.ContextBlock(_goal!.Condition));

        return blocks;
    }

    /// <summary>Why a goal pauses after a turn that did not succeed.</summary>
    private static string TurnPause(TurnResult result)
    {
        return result.IsCanceled ? "the turn was canceled" : "the turn failed";
    }

    /// <summary>
    ///     The goal check after a successful turn whose rounds made <paramref name="toolCalls" /> calls: one request with the
    ///     stable prefix, the transcript and <see cref="GoalCheck.CheckPrompt" />, the session's tools sent with
    ///     <c>tool_choice: none</c>, through the provider-diagnostics decorator over the raw provider only (no tool, hook or
    ///     repair runs). Nothing of it is committed, persisted or printed; its usage counts like a turn's. Ctrl+C cancels
    ///     it; a canceled session token rethrows. Prints the verdict line, writes the jsonl <c>goal</c> event and ends the
    ///     goal on a final verdict.
    /// </summary>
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
        var client = _providerPipelines.Diagnostics(_provider, RecordRootProviderCall);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ChatResponse response;
        try
        {
            using (_terminal.RegisterTurnCancellation(cts))
            {
                response = await client.GetResponseAsync(messages, options, cts.Token);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return cts.IsCancellationRequested
                ? PauseGoal("the goal check was canceled", canceled: true)
                : PauseGoal($"the goal check failed: {ex.Message}");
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

    /// <summary>Stops the goal loop and keeps the goal set: one stderr line saying why.</summary>
    private GoalStep PauseGoal(string why, bool canceled = false)
    {
        _terminal.WriteError($"◎ goal paused: {DisplayText.Safe(why)}; the goal stays set");

        return new GoalStep(GoalStepKind.Paused, why, canceled);
    }

    /// <summary>How a goal check ended the loop, or that it goes on.</summary>
    private enum GoalStepKind
    {
        Continue,
        Achieved,
        Impossible,
        Paused
    }

    /// <summary>
    ///     A goal check's outcome: <see cref="Text" /> is the check's reason (to continue with, or why the goal is
    ///     impossible), or why the goal paused; <see cref="Canceled" /> marks a pause by Ctrl+C during the check.
    /// </summary>
    private readonly record struct GoalStep(GoalStepKind Kind, string Text, bool Canceled = false);

    /// <summary>The active goal: its condition, the turns checked, the last check's reason and the stall count.</summary>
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
