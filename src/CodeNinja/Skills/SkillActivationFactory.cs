using Microsoft.Extensions.Logging;

namespace CodeNinja.Skills;

public sealed class SkillActivationFactory(ILogger<SkillActivation> logger)
{
    // Use print only for the root terminal. The logger already records the warning in the active session.
    public SkillActivation Create(Func<SkillCatalog> catalog, Func<int>? maxResultChars = null, Action<string>? print = null)
    {
        return new SkillActivation(catalog, logger, maxResultChars, print);
    }
}
