using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Providers;

/// <summary>
///     Builds the provider-client decorators that log, with the container's loggers: each <c>provider</c> and
///     <c>retry</c> event goes to the session log of the scope it is logged in.
/// </summary>
public sealed class ProviderPipelineFactory(ILogger<ProviderDiagnosticsChatClient> diagnosticsLogger, ILogger<RepairChatClient> repairLogger)
{
    /// <param name="onCall">Also gets each request's record, for uses other than the log (usage tracking, jsonl events).</param>
    public ProviderDiagnosticsChatClient Diagnostics(IChatClient inner, Action<ProviderCallRecord>? onCall = null)
    {
        return new ProviderDiagnosticsChatClient(inner, diagnosticsLogger, onCall);
    }

    public RepairChatClient Repair(IChatClient inner, int maxRepairs)
    {
        return new RepairChatClient(inner, maxRepairs, repairLogger);
    }
}
