using System.Text.Json.Serialization;

namespace CodeNinja.Agents;

[JsonSerializable(typeof(SubagentRoutePoint.State))]
[JsonSerializable(typeof(StartupDialogPoint.State), TypeInfoPropertyName = "StartupDialogState")]
[JsonSerializable(typeof(InputEscalatePoint.State), TypeInfoPropertyName = "InputEscalateState")]
[JsonSerializable(typeof(InputReplyPoint.State), TypeInfoPropertyName = "InputReplyState")]
[JsonSerializable(typeof(ChildRouteOpinion))]
internal sealed partial class AgentsJsonContext : JsonSerializerContext
{
    public static AgentsJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());

    public static AgentsJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}
