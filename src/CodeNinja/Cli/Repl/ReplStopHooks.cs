using CodeNinja.Config;
using CodeNinja.Hooks;

namespace CodeNinja.Cli;

/// <summary>
///     The <c>Stop</c>/<c>SubagentStop</c> continuation loop (AD-8) that the root session, a CodeNinja child and an external
///     runner's child share (B4).
/// </summary>
public partial class Repl
{
    /// <summary>
    ///     Runs the <paramref name="hookEvent" /> hooks after each result that is not <paramref name="settled" />, and while
    ///     they block, continues with <paramref name="continueAsync" />, at most <c>hooks.maxStopContinuations</c> times. A
    ///     block that cannot be continued (<paramref name="refused" />, or the cap reached) logs one <c>hook</c> record with
    ///     <c>event</c>, <c>outcome</c>, <c>reason</c>, <c>continuations</c> and <c>maxStopContinuations</c>.
    /// </summary>
    /// <param name="result">The result of the turn the hooks run after.</param>
    /// <param name="context">The hooks' context, given whether a continuation has already run (<c>stop_hook_active</c>).</param>
    /// <param name="settled">Whether a result ends the loop before its hooks run, such as a failure or a cancellation.</param>
    /// <param name="refused">
    ///     The outcome and reason logged when a result cannot be continued although a hook blocks; null when it can (the
    ///     cap is checked after it).
    /// </param>
    /// <param name="continueAsync">Runs the continuation turn for the current result and the blocking hook result.</param>
    /// <returns>The last result: the first that is settled, not blocked, or not continued.</returns>
    private async Task<T> RunStopHookLoopAsync<T>(
        T result,
        HookRunner hooks,
        IHookDiagnostics? diagnostics,
        string hookEvent,
        Func<bool, HookContext> context,
        Func<T, bool> settled,
        Func<T, StopRefusal?>? refused,
        Func<T, MergedHookResult, Task<T>> continueAsync,
        CancellationToken cancellationToken)
    {
        var maxStopContinuations = _settings.Hooks?.MaxStopContinuations ?? 3;
        var continuations = 0;
        while (!settled(result))
        {
            var stopResult = await hooks.RunHooksAsync(hookEvent, context(continuations > 0), cancellationToken);

            if (!stopResult.IsBlocked)
            {
                break;
            }

            var refusal = refused?.Invoke(result)
                          ?? (continuations >= maxStopContinuations ? new StopRefusal("cap_reached", "Max stop continuations reached") : null);
            if (refusal is { } stop)
            {
                diagnostics?.Write("hook", new
                {
                    @event = hookEvent,
                    outcome = stop.Outcome,
                    reason = stop.Reason,
                    continuations,
                    maxStopContinuations
                });

                break;
            }

            continuations++;
            result = await continueAsync(result, stopResult);
        }

        return result;
    }

    /// <summary>Why a blocked result is not continued: the <c>outcome</c> and <c>reason</c> of the <c>hook</c> record.</summary>
    private sealed record StopRefusal(string Outcome, string Reason);
}
