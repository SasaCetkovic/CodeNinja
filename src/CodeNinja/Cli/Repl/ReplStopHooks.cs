using CodeNinja.Hooks;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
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
                _logger.StopContinuationRefused(loop.HookEvent, stop.Outcome, stop.Reason, continuations, maxStopContinuations);

                break;
            }

            continuations++;
            result = await loop.ContinueAsync(result, stopResult);
        }

        return result;
    }

    // The reason follows the real context blocks in the prompt, so escape tags to prevent forged blocks.
    private static string StopContinuationPrompt(MergedHookResult stopResult, string fallback)
    {
        return !string.IsNullOrWhiteSpace(stopResult.Reason) ? HookModels.EscapeContextTags(stopResult.Reason) : fallback;
    }

    private sealed record StopRefusal(string Outcome, string Reason);

    private sealed record StopHookLoop<T>
    {
        public required HookRunner Hooks { get; init; }

        public required string HookEvent { get; init; }

        public required Func<bool, HookContext> Context { get; init; }

        public required Func<T, bool> Settled { get; init; }

        public Func<T, StopRefusal?>? Refused { get; init; }

        public required Func<T, MergedHookResult, Task<T>> ContinueAsync { get; init; }
    }
}
