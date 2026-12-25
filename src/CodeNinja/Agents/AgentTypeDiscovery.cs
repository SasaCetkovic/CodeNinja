using Microsoft.Extensions.Logging;

namespace CodeNinja.Agents;

// Resume defers warnings until it succeeds so they go to the resumed session's log.
public sealed class AgentTypeDiscovery(ILogger<AgentTypeDiscovery> logger)
{
    public AgentTypeCatalog Discover(
        string projectRoot,
        Settings? settings,
        string? userHomeOverride,
        ICollection<string>? deferred = null)
    {
        var warnings = new List<string>();
        var catalog = AgentTypeCatalog.Discover(projectRoot, settings, userHomeOverride, warnings.Add);
        Collect(warnings, deferred);

        return catalog;
    }

    public void WarnUnknownReferences(
        AgentTypeCatalog catalog,
        IEnumerable<string> toolNames,
        IEnumerable<string> skillNames,
        ICollection<string>? deferred = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var warnings = new List<string>();
        catalog.WarnUnknownReferences(toolNames, skillNames, warnings.Add);
        Collect(warnings, deferred);
    }

    public void Log(IEnumerable<string> warnings)
    {
        foreach (var warning in warnings)
        {
            logger.AgentWarning(warning);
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
