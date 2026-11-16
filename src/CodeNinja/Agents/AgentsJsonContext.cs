using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Decisions;

namespace CodeNinja.Agents;

/// <summary>
///     Source-generated metadata for the Agents records that are serialized: the <c>subagent.route</c> state and opinion,
///     and the <c>claude.dialog</c>, <c>input.escalate</c> and <c>input.reply</c> states.
/// </summary>
[JsonSerializable(typeof(SubagentRoutePoint.State))]
[JsonSerializable(typeof(ClaudeDialogPoint.State), TypeInfoPropertyName = "ClaudeDialogState")]
[JsonSerializable(typeof(InputEscalatePoint.State), TypeInfoPropertyName = "InputEscalateState")]
[JsonSerializable(typeof(InputReplyPoint.State), TypeInfoPropertyName = "InputReplyState")]
[JsonSerializable(typeof(ChildRouteOpinion))]
internal sealed partial class AgentsJsonContext : JsonSerializerContext
{
    /// <summary>The decision request options with this context's metadata.</summary>
    public static JsonSerializerOptions Wire => field ??= DecisionJson.OptionsWith(Default);

    /// <summary>The diagnostics field settings with this context's metadata.</summary>
    public static JsonSerializerOptions Diagnostics => field ??= DiagnosticFields.OptionsWith(Default);
}
