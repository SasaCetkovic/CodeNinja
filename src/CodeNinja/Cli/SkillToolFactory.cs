using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public static class SkillToolFactory
{
    private const string _DefaultDescription = "Activate a skill from the available skills catalog. Returns its complete instructions and base directory. Read resources with Read and execute scripts with Bash when needed.";

    public static string Description(string shellTool)
    {
        return shellTool == BashTool.Name
            ? _DefaultDescription
            : _DefaultDescription.Replace($"with {BashTool.Name} when", $"with {shellTool} when", StringComparison.Ordinal);
    }

    public static ToolFunction Create(
        SkillActivation activation,
        Func<IEnumerable<ChatMessage>>? transcriptProvider = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(activation);

        return new ToolFunction(
            SkillActivation.Name,
            description ?? _DefaultDescription,
            SkillActivation.Schema,
            ToolAccess.Read,
            (args, ct) =>
            {
                var context = FunctionInvokingChatClient.CurrentContext;
                var transcript = (IEnumerable<ChatMessage>?)context?.Messages ?? transcriptProvider?.Invoke() ?? [];

                return activation.ActivateAsync(ToolArgs.GetString(args, "name") ?? string.Empty, context, transcript, ct);
            },
            preserveSuccessfulResult: true,
            invocationCompleted: activation.Complete);
    }
}
