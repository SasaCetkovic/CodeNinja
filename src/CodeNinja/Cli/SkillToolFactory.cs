using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     Centralizes description, schema, and activation delegate setup for the "Skill" <see cref="ToolFunction" />.
/// </summary>
public static class SkillToolFactory
{
    public const string DefaultDescription =
        "Activate a skill from the available skills catalog. Returns its complete instructions and base directory. Read resources with Read and execute scripts with Bash when needed.";

    /// <summary>
    ///     The description for a session whose shell tool is <paramref name="shellTool" />: <see cref="DefaultDescription" />
    ///     for <c>Bash</c>, otherwise the same text naming that tool.
    /// </summary>
    public static string Description(string shellTool)
    {
        return shellTool == BashTool.Name
            ? DefaultDescription
            : DefaultDescription.Replace($"with {BashTool.Name} when", $"with {shellTool} when", StringComparison.Ordinal);
    }

    public static ToolFunction Create(
        Func<SkillCatalog> catalogProvider,
        Func<int>? maxResultChars = null,
        Action<string>? warningAction = null,
        Func<IEnumerable<ChatMessage>>? transcriptProvider = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(catalogProvider);

        var activation = new SkillActivation(catalogProvider, maxResultChars, warningAction);

        return new ToolFunction(
            SkillActivation.Name,
            description ?? DefaultDescription,
            SkillActivation.Schema,
            "read",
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