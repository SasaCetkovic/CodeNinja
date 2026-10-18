using CodeNinja.Config;
using CodeNinja.Hooks;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tools;

/// <summary>
///     Builds <see cref="ToolInvoker" />s with the container's logger and the process's display-read budget: each
///     <c>loop</c> event goes to the session log of the scope it is logged in.
/// </summary>
public sealed class ToolInvokerFactory(ILogger<ToolInvoker> logger, DisplayReadBudget displayReads)
{
    public ToolInvoker Create(
        string sessionFolder,
        string sessionId,
        ToolSettings settings,
        ModeGate? gate = null,
        HookRunner? hookRunner = null,
        HookAgentIdentity? agentIdentity = null)
    {
        return new ToolInvoker(sessionFolder, sessionId, settings, displayReads, logger, gate, hookRunner, agentIdentity);
    }
}
