using System.Text.Json.Serialization;

namespace CodeNinja.Agents;

[JsonSerializable(typeof(SubagentRoutePoint.State))]
[JsonSerializable(typeof(ClaudeDialogPoint.State), TypeInfoPropertyName = "ClaudeDialogState")]
[JsonSerializable(typeof(InputEscalatePoint.State), TypeInfoPropertyName = "InputEscalateState")]
[JsonSerializable(typeof(InputReplyPoint.State), TypeInfoPropertyName = "InputReplyState")]
[JsonSerializable(typeof(ChildRouteOpinion))]
internal sealed partial class AgentsJsonContext : JsonSerializerContext
{
    public static AgentsJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());

    public static AgentsJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}
