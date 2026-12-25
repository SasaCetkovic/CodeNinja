using Microsoft.Extensions.Logging;

namespace CodeNinja.Hooks;

// Use the container's logger so each hook event goes to the active session.
public sealed class HookRunnerFactory(ILogger<HookRunner> logger, IHookProcessExecutor executor)
{
    public HookRunner Create(Settings settings, IAskBrake? askBrake = null, IHookProcessExecutor? executorOverride = null)
    {
        return new HookRunner(settings, executorOverride ?? executor, logger, askBrake);
    }
}
