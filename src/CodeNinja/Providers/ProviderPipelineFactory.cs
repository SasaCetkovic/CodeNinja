using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Providers;

// Use the container's loggers so provider and retry events reach the current session's log.
public sealed class ProviderPipelineFactory(ILogger<ProviderDiagnosticsChatClient> diagnosticsLogger, ILogger<RepairChatClient> repairLogger)
{
    public ProviderDiagnosticsChatClient Diagnostics(IChatClient inner, Action<ProviderCallRecord>? onCall = null)
    {
        return new ProviderDiagnosticsChatClient(inner, diagnosticsLogger, onCall);
    }

    public RepairChatClient Repair(IChatClient inner, int maxRepairs)
    {
        return new RepairChatClient(inner, maxRepairs, repairLogger);
    }
}
