using CodeNinja.Config;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Skills;

/// <summary>
///     Discovers the skill catalog (<see cref="SkillCatalog.Discover" />) and logs each discovery warning as a
///     <c>skill-warning</c> event, never on the terminal: at once, or later through <see cref="Log" /> when the caller
///     collects them first (a resume logs them only once it succeeds, to the resumed session).
/// </summary>
public sealed class SkillDiscovery(ILogger<SkillDiscovery> logger)
{
    /// <param name="deferred">Collects the warnings instead of logging them; null logs them now.</param>
    public SkillCatalog Discover(
        string projectRoot,
        Settings? settings = null,
        string? userHomeOverride = null,
        string? xdgConfigHomeOverride = null,
        ICollection<string>? deferred = null)
    {
        var warnings = new List<string>();
        var catalog = SkillCatalog.Discover(projectRoot, settings, userHomeOverride, xdgConfigHomeOverride, warnings.Add);
        Collect(warnings, deferred);

        return catalog;
    }

    /// <summary>Logs warnings collected earlier, in their order.</summary>
    public void Log(IEnumerable<string> warnings)
    {
        foreach (var warning in warnings)
        {
            logger.SkillWarning(warning);
        }
    }

    private void Collect(List<string> warnings, ICollection<string>? deferred)
    {
        if (deferred is null)
        {
            Log(warnings);

            return;
        }

        foreach (var warning in warnings)
        {
            deferred.Add(warning);
        }
    }
}
