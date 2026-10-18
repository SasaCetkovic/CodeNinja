using CodeNinja.Config;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Jev;

/// <summary>
///     Builds <see cref="JevDecisions" /> with the container's logger and the Jev <see cref="HttpClient" />. One runner
///     serves a whole REPL, its children included: each <c>jev</c> event goes to the session log of the scope it is
///     logged in.
/// </summary>
public sealed class JevDecisionsFactory(ILogger<JevDecisions> logger, HttpClient httpClient)
{
    /// <summary>The runner resolved settings make (<see cref="JevDecisions.CreateClient" />).</summary>
    public JevDecisions Create(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return new JevDecisions(JevDecisions.CreateClient(settings, httpClient), settings.Jev ?? new JevSettings(), logger);
    }

    /// <summary>A runner around <paramref name="client" />; <paramref name="settings" /> still gate it.</summary>
    public JevDecisions Create(IJevClient? client, JevSettings? settings)
    {
        return new JevDecisions(client, settings, logger);
    }
}
