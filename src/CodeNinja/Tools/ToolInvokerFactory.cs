using CodeNinja.Hooks;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tools;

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
