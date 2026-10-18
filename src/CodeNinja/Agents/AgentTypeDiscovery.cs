using CodeNinja.Config;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Agents;

/// <summary>
///     Discovers the agent types (<see cref="AgentTypeCatalog.Discover" />) and checks their references, logging each
///     warning as an <c>agent-warning</c> event, never on the terminal: at once, or later through <see cref="Log" /> when
///     the caller collects them first (a resume logs them only once it succeeds, to the resumed session).
/// </summary>
public sealed class AgentTypeDiscovery(ILogger<AgentTypeDiscovery> logger)
{
    /// <param name="deferred">Collects the warnings instead of logging them; null logs them now.</param>
    public AgentTypeCatalog Discover(
        string projectRoot,
        Settings? settings,
        string? userHomeOverride,
        Func<string, string?>? resolveExecutable,
        ICollection<string>? deferred = null)
    {
        var warnings = new List<string>();
        var catalog = AgentTypeCatalog.Discover(projectRoot, settings, userHomeOverride, warnings.Add, resolveExecutable);
        Collect(warnings, deferred);

        return catalog;
    }

    /// <summary>The catalog's references to unknown tools and skills (<see cref="AgentTypeCatalog.WarnUnknownReferences" />).</summary>
    /// <param name="deferred">Collects the warnings instead of logging them; null logs them now.</param>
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

    /// <summary>Logs warnings collected earlier, in their order.</summary>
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
