using Microsoft.Extensions.Logging;

namespace CodeNinja.Decisions;

/// <summary>
///     Builds <see cref="DecisionRunner" />s with the container's logger, engine factory and clock. One runner serves a whole
///     REPL, its children included: each <c>jev</c> event goes to the session log of the scope it is logged in, and a
///     backoff one decision starts holds back every later one.
/// </summary>
public sealed class DecisionRunnerFactory(ILogger<DecisionRunner> logger, IDecisionEngineFactory engines, TimeProvider time)
{
    /// <summary>The runner resolved settings make, around the engine <see cref="IDecisionEngineFactory.Create" /> gives for them.</summary>
    public IDecisionRunner Create(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return new DecisionRunner(engines.Create(settings), settings.Jev ?? new JevSettings(), logger, time);
    }

    /// <summary>A runner around <paramref name="engine" />; <paramref name="settings" /> still gate it.</summary>
    public IDecisionRunner Create(IDecisionEngine? engine, JevSettings? settings)
    {
        return new DecisionRunner(engine, settings, logger, time);
    }
}
