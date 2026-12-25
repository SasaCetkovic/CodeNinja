using Microsoft.Extensions.Logging;

namespace CodeNinja.Decisions;

// Share a runner across the REPL and its children so all decisions respect the same backoff.
public sealed class DecisionRunnerFactory(ILogger<DecisionRunner> logger, IDecisionEngineFactory engines, TimeProvider time)
{
    public IDecisionRunner Create(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return new DecisionRunner(engines.Create(settings), settings.Jev ?? new JevSettings(), logger, time);
    }

    public IDecisionRunner Create(IDecisionEngine? engine, JevSettings? settings)
    {
        return new DecisionRunner(engine, settings, logger, time);
    }
}
