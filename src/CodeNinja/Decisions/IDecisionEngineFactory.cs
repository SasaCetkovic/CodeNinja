namespace CodeNinja.Decisions;

public interface IDecisionEngineFactory
{
    IDecisionEngine? Create(Settings settings);
}
