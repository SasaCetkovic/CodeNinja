using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Config;
using CodeNinja.Jev;

namespace CodeNinja.Agents;

/// <summary>Source-generated metadata for the Agents records that are serialized: the <c>subagent.route</c> state and opinion.</summary>
[JsonSerializable(typeof(SubagentRoutePoint.State))]
[JsonSerializable(typeof(ChildRouteOpinion))]
internal sealed partial class AgentsJsonContext : JsonSerializerContext
{
    /// <summary>The Jev wire options with this context's metadata.</summary>
    public static JsonSerializerOptions Wire => field ??= JevWire.OptionsWith(Default);

    /// <summary>The diagnostics field settings with this context's metadata.</summary>
    public static JsonSerializerOptions Diagnostics => field ??= DiagnosticFields.OptionsWith(Default);
}
