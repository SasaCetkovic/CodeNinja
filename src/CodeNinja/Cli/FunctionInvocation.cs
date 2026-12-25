using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public static class FunctionInvocation
{
    // Internal tools such as InvalidToolCall must be callable without advertising them to the model.
    public static FunctionInvokingChatClient Wrap(IChatClient inner, ToolSettings settings, ToolInvoker invoker, IEnumerable<AITool>? additionalTools = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(invoker);

        return new FunctionInvokingChatClient(inner)
        {
            AllowConcurrentInvocation = true,
            MaximumIterationsPerRequest = settings.EffectiveMaxIterations,
            FunctionInvoker = invoker.InvokeAsync,
            AdditionalTools = additionalTools?.ToList()
        };
    }
}