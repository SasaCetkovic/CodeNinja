using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    /// <summary>
    /// Executes a single one-shot prompt turn over <see cref="TurnLoop"/> (AD-14), persisting the exchange
    /// units to <see cref="SessionStore"/>.
    /// Returns 0 on success (with the final answer delivered to stdout via terminal) or 1 on turn failure/cancellation.
    /// With <c>--output-format jsonl</c>, the event stream starts here and ends with exactly one <c>result</c> or
    /// <c>error</c>, also when an exception escapes. A run whose context fills up hands off to a fresh session and
    /// continues there (FR28); the stream's tool events follow it.
    /// </summary>
    public async Task<int> RunOneShotAsync(string prompt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        string trimmedPrompt = prompt.Trim();

        var jsonLines = JsonLines;
        if (jsonLines == null)
        {
            return await RunOneShotCoreAsync(trimmedPrompt, null, onSessionSwitched: null, cancellationToken).ConfigureAwait(false);
        }

        jsonLines.Start(_session.SessionId, _profileName, _requestedMode);
        Action<ToolCallStarted> onStarted = call => jsonLines.ToolCallStarted(call);
        Action<ToolCallCompleted> onCompleted = call => jsonLines.ToolCallCompleted(call);
        var invoker = _toolInvoker;
        invoker.CallStarted += onStarted;
        invoker.CallCompleted += onCompleted;

        // A handoff binds a fresh session with its own tool invoker; the stream moves to it.
        void FollowToolInvoker()
        {
            invoker.CallStarted -= onStarted;
            invoker.CallCompleted -= onCompleted;
            invoker = _toolInvoker;
            invoker.CallStarted += onStarted;
            invoker.CallCompleted += onCompleted;
        }

        try
        {
            return await RunOneShotCoreAsync(trimmedPrompt, jsonLines, FollowToolInvoker, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The stream is closed already when the run ended normally; this only covers an escaping exception.
            bool cancelled = ex is OperationCanceledException;
            jsonLines.Error(cancelled ? "Turn cancelled." : ex.Message, cancelled);
            throw;
        }
        finally
        {
            invoker.CallStarted -= onStarted;
            invoker.CallCompleted -= onCompleted;
        }
    }

    /// <summary>
    /// The one-shot run: the prompt's turn and its Stop hooks, then, while a turn stops for a handoff or fails as too
    /// long, an automatic handoff and <see cref="Handoff.ContinuePrompt"/> in the fresh session, which follows the same
    /// rules (FR28). The last turn's answer is delivered. A turn stops for a handoff only while the run has made fewer
    /// than <c>context.maxHandoffs</c>, so at the limit it continues in the current session; a too-long rejection at
    /// the limit ends the run with code 1.
    /// </summary>
    /// <param name="onSessionSwitched">Called after each handoff, once the fresh session is bound.</param>
    private async Task<int> RunOneShotCoreAsync(string trimmedPrompt, JsonLinesOutput? jsonLines, Action? onSessionSwitched,
        CancellationToken cancellationToken)
    {
        await EnsureSessionStartAsync("startup", cancellationToken).ConfigureAwait(false);

        var promptHookResult = await RunUserPromptSubmitHookAsync(trimmedPrompt, cancellationToken).ConfigureAwait(false);
        if (promptHookResult.IsBlocked)
        {
            jsonLines?.Error(PromptBlockReason(promptHookResult), cancelled: false);
            return 1;
        }

        string? skillHint = await SkillHintAsync(trimmedPrompt, cancellationToken).ConfigureAwait(false);
        string prompt = trimmedPrompt;
        var contextBlocks = PrepareTurnContextBlocks(promptHookResult, skillHint: skillHint);

        int maxHandoffs = _settings.Context?.MaxHandoffs ?? ContextSettings.DefaultMaxHandoffs;
        int handoffs = 0;
        TurnResult result;
        // Only a one-shot run's turns, Stop-hook continuations included, stop for a handoff, and only below the limit.
        _handOffAfterRound = () => handoffs < maxHandoffs && IsOverHandoffPercent();
        try
        {
            while (true)
            {
                var turnLoop = new TurnLoop(_session, _currentClient, _terminal, _tools, _toolInvoker, _handOffAfterRound);
                result = await turnLoop.RunTurnAsync(prompt, _currentPrefix, cancellationToken, contextBlocks).ConfigureAwait(false);

                result = await HandleStopHooksAsync(result, cancellationToken).ConfigureAwait(false);

                bool tooLong = !result.IsSuccess && !result.IsCancelled && ContextOverflow.IsContextTooLong(result.Error);
                if (!result.IsHandedOff && !tooLong)
                {
                    break;
                }

                // Only a too-long rejection gets here at the limit: the threshold no longer stops a turn there.
                if (handoffs >= maxHandoffs)
                {
                    string message = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"the run reached context.maxHandoffs ({maxHandoffs}) and cannot hand off again");
                    _terminal.WriteError("Error: " + message);
                    jsonLines?.Error(message, cancelled: false);
                    return 1;
                }
                handoffs++;

                if (tooLong)
                {
                    // Text the rejected response streamed was never committed, so it gets no assistant event.
                    jsonLines?.ResponseDiscarded();
                }

                // The notes request carries the same transcript, so it is skipped when the context is already full.
                var outcome = await AutoHandoffAsync(skipNotes: tooLong || IsContextFull(), jsonLines, cancellationToken)
                    .ConfigureAwait(false);
                if (outcome.Cancelled)
                {
                    jsonLines?.Error("Handoff cancelled.", cancelled: true);
                    return 1;
                }
                if (!outcome.Continued)
                {
                    jsonLines?.Error(outcome.Failure ?? "Handoff failed.", cancelled: false);
                    return 1;
                }

                onSessionSwitched?.Invoke();
                // No UserPromptSubmit hook and no skill hint: the blocks are the mode, the handoff and SessionStart's.
                prompt = Handoff.ContinuePrompt;
                contextBlocks = PrepareTurnContextBlocks();
            }
        }
        finally
        {
            _handOffAfterRound = null;
        }

        if (result.IsSuccess)
        {
            string answer = result.AssistantMessage?.Text ?? string.Empty;
            if (jsonLines != null)
            {
                // The stream is the Repl's own, so its result does not depend on which terminal this is.
                jsonLines.Result(answer);
            }
            else if (_terminal is OneShotTerminal oneShotTerminal)
            {
                oneShotTerminal.DeliverFinalAnswer(answer);
            }
            else
            {
                if (!string.IsNullOrEmpty(answer))
                {
                    _terminal.Write(answer);
                    if (!answer.EndsWith('\n'))
                    {
                        _terminal.WriteLine();
                    }
                }
            }
            return 0;
        }

        jsonLines?.Error(result.IsCancelled ? "Turn cancelled." : result.Error?.Message ?? "Turn failed.",
            cancelled: result.IsCancelled);
        return 1;
    }

    /// <summary>The effective <c>context.handoffPercent</c>: the setting, or its default.</summary>
    private int HandoffPercent => _settings.Context?.HandoffPercent ?? ContextSettings.DefaultHandoffPercent;

    /// <summary>
    /// FR28: whether the last provider-reported prompt tokens are over <c>context.handoffPercent</c> of the current
    /// profile's <c>contextWindow</c> and have grown past the session's starting fill (its first reported prompt
    /// tokens), so a session that starts over the threshold hands off only once it grows; false without a window or a
    /// report.
    /// </summary>
    private bool IsOverHandoffPercent() =>
        _currentProfile.ContextWindow is int window and > 0 && _promptTokens.Last is long tokens &&
        tokens * 100 > (long)HandoffPercent * window && _promptTokens.First is long startingFill && tokens > startingFill;

    /// <summary>Whether the last provider-reported prompt tokens already fill the current profile's <c>contextWindow</c>.</summary>
    private bool IsContextFull() =>
        _currentProfile.ContextWindow is int window and > 0 && _promptTokens.Last is long tokens && tokens >= window;
}
