using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
/// Configures the FunctionInvokingChatClient layer of the pipeline (AD-3): turn loop → FICC → protocol client.
/// </summary>
public static class FunctionInvocation
{
    public static FunctionInvokingChatClient Wrap(IChatClient inner, ToolSettings settings, ToolInvoker invoker)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(invoker);

        return new FunctionInvokingChatClient(inner)
        {
            AllowConcurrentInvocation = true,
            MaximumIterationsPerRequest = settings.MaxIterations > 0 ? settings.MaxIterations : new ToolSettings().MaxIterations,
            FunctionInvoker = invoker.InvokeAsync
        };
    }
}
