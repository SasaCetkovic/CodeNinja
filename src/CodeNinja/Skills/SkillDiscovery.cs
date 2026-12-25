using Microsoft.Extensions.Logging;

namespace CodeNinja.Skills;

public sealed class SkillDiscovery(ILogger<SkillDiscovery> logger)
{
    // Defer warnings until resume succeeds so they go to the resumed session's log.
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
