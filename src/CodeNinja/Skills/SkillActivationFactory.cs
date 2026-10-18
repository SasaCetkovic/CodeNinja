using Microsoft.Extensions.Logging;

namespace CodeNinja.Skills;

/// <summary>
///     Builds <see cref="SkillActivation" />s with the container's logger: the body-size <c>skill-warning</c> goes to the
///     session log of the scope it is logged in.
/// </summary>
public sealed class SkillActivationFactory(ILogger<SkillActivation> logger)
{
    /// <param name="print">Also shows the body-size warning (the root session's terminal); never a log.</param>
    public SkillActivation Create(Func<SkillCatalog> catalog, Func<int>? maxResultChars = null, Action<string>? print = null)
    {
        return new SkillActivation(catalog, logger, maxResultChars, print);
    }
}
