using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Hooks;

namespace CodeNinja.Cli;

/// <summary>
///     The <c>Stop</c>/<c>SubagentStop</c> continuation loop that the root session, a CodeNinja child and an external
///     runner's child share.
/// </summary>
public partial class Repl
{
    /// <summary>
    ///     Runs the <see cref="StopHookLoop{T}.HookEvent" /> hooks after each result that is not
    ///     <see cref="StopHookLoop{T}.Settled" />, and while they block, continues with
    ///     <see cref="StopHookLoop{T}.ContinueAsync" />, at most <c>hooks.maxStopContinuations</c> times. A block that cannot
    ///     be continued (<see cref="StopHookLoop{T}.Refused" />, or the cap reached) logs one <c>hook</c> record with
    ///     <c>event</c>, <c>outcome</c>, <c>reason</c>, <c>continuations</c> and <c>maxStopContinuations</c>.
    /// </summary>
    /// <param name="result">The result of the turn the hooks run after.</param>
    /// <param name="loop">The hooks, their context and how a result is settled, refused or continued.</param>
    /// <returns>The last result: the first that is settled, not blocked, or not continued.</returns>
    private async Task<T> RunStopHookLoopAsync<T>(T result, StopHookLoop<T> loop, CancellationToken cancellationToken)
    {
        var maxStopContinuations = _settings.Hooks?.MaxStopContinuations ?? 3;
        var continuations = 0;
        while (!loop.Settled(result))
        {
            var stopResult = await loop.Hooks.RunHooksAsync(loop.HookEvent, loop.Context(continuations > 0), cancellationToken);

            if (!stopResult.IsBlocked)
            {
                break;
            }

            var refusal = loop.Refused?.Invoke(result)
                          ?? (continuations >= maxStopContinuations ? new StopRefusal("cap_reached", "Max stop continuations reached") : null);
            if (refusal is { } stop)
            {
                loop.Diagnostics?.Write("hook", new JsonObject
                {
                    ["event"] = loop.HookEvent,
                    ["outcome"] = stop.Outcome,
                    ["reason"] = stop.Reason,
                    ["continuations"] = continuations,
                    ["maxStopContinuations"] = maxStopContinuations
                });

                break;
            }

            continuations++;
            result = await loop.ContinueAsync(result, stopResult);
        }

        return result;
    }

    /// <summary>
    ///     The prompt a blocking hook continues a CodeNinja turn with: its reason with the context tags escaped, or
    ///     <paramref name="fallback" /> when it gives none. The reason becomes the user prompt after the real context
    ///     blocks, so it cannot forge one.
    /// </summary>
    private static string StopContinuationPrompt(MergedHookResult stopResult, string fallback)
    {
        return !string.IsNullOrWhiteSpace(stopResult.Reason) ? HookModels.EscapeContextTags(stopResult.Reason) : fallback;
    }

    /// <summary>Why a blocked result is not continued: the <c>outcome</c> and <c>reason</c> of the <c>hook</c> record.</summary>
    private sealed record StopRefusal(string Outcome, string Reason);

    /// <summary>One <c>Stop</c> or <c>SubagentStop</c> continuation loop for <see cref="RunStopHookLoopAsync{T}" />.</summary>
    private sealed record StopHookLoop<T>
    {
        /// <summary>The hook runner whose hooks run after each result.</summary>
        public required HookRunner Hooks { get; init; }

        /// <summary>The log a refused continuation is recorded in.</summary>
        public required IHookDiagnostics? Diagnostics { get; init; }

        /// <summary>The hook event: <c>Stop</c> or <c>SubagentStop</c>.</summary>
        public required string HookEvent { get; init; }

        /// <summary>The hooks' context, given whether a continuation has already run (<c>stop_hook_active</c>).</summary>
        public required Func<bool, HookContext> Context { get; init; }

        /// <summary>Whether a result ends the loop before its hooks run, such as a failure or a cancellation.</summary>
        public required Func<T, bool> Settled { get; init; }

        /// <summary>
        ///     The outcome and reason logged when a result cannot be continued although a hook blocks; null when it can (the
        ///     cap is checked after it). No refusal when unset.
        /// </summary>
        public Func<T, StopRefusal?>? Refused { get; init; }

        /// <summary>Runs the continuation turn for the current result and the blocking hook result.</summary>
        public required Func<T, MergedHookResult, Task<T>> ContinueAsync { get; init; }
    }
}
