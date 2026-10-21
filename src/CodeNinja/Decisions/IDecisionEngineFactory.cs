namespace CodeNinja.Decisions;

/// <summary>
///     Makes the engine resolved settings call for: null when the settings give none (not opted in, or no usable key), and
///     every decision then falls back.
/// </summary>
public interface IDecisionEngineFactory
{
    IDecisionEngine? Create(Settings settings);
}
