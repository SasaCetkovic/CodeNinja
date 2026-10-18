using CodeNinja.Config;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Hooks;

/// <summary>
///     Builds <see cref="HookRunner" />s with the container's logger and hook process executor: each <c>hook</c> event goes
///     to the session log of the scope it is logged in.
/// </summary>
public sealed class HookRunnerFactory(ILogger<HookRunner> logger, IHookProcessExecutor executor)
{
    /// <param name="executorOverride">An executor to run the hooks with instead of the container's (a test seam).</param>
    public HookRunner Create(Settings settings, JevAskBrake? askBrake = null, IHookProcessExecutor? executorOverride = null)
    {
        return new HookRunner(settings, executorOverride ?? executor, logger, askBrake);
    }
}
