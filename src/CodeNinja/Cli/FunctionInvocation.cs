using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     Configures the FunctionInvokingChatClient layer of the pipeline (AD-3): turn loop → FICC → repair decorator → protocol client.
/// </summary>
public static class FunctionInvocation
{
    /// <param name="additionalTools">Tools FICC may invoke that are never sent in the <c>tools</c> parameter (e.g. <c>InvalidToolCall</c>).</param>
    public static FunctionInvokingChatClient Wrap(
        IChatClient inner,
        ToolSettings settings,
        ToolInvoker invoker,
        IEnumerable<AITool>? additionalTools = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(invoker);

        return new FunctionInvokingChatClient(inner)
        {
            AllowConcurrentInvocation = true,
            MaximumIterationsPerRequest = settings.MaxIterations > 0 ? settings.MaxIterations : new ToolSettings().MaxIterations,
            FunctionInvoker = invoker.InvokeAsync,
            AdditionalTools = additionalTools?.ToList()
        };
    }
}