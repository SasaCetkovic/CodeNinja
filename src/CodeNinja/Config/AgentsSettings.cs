using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Settings of sub-agents (<c>agents.*</c>). <c>Runners</c> (<c>agents.runners</c>) forces agent types onto a
///     runtime: a key is an agent type name, matched exactly and case-sensitively, or <see cref="AllTypes" />, and a value is
///     one of <see cref="RunnerValues" />, matched exactly. A type runs on its own name's entry, else the
///     <see cref="AllTypes" /> entry, else its own <c>runner</c>, else as a CodeNinja child; a call without
///     <c>subagent_type</c> runs on the <see cref="AllTypes" /> entry, else as a CodeNinja child. Layers merge entry by
///     entry, a higher layer's entry for the same name winning.
/// </summary>
public record AgentsSettings([property: JsonPropertyName("runners")] Dictionary<string, string>? Runners = null)
{
    /// <summary>The <c>agents.runners</c> key that applies to every agent type and to calls without a type.</summary>
    public const string AllTypes = "*";

    /// <summary>The <c>agents.runners</c> value that runs a CodeNinja child instead of an external CLI.</summary>
    public const string CodeNinjaRunner = "codeninja";

    /// <summary>
    ///     The values <c>agents.runners</c> accepts: the external runners <c>claude</c> and <c>agy</c> (spelled out here,
    ///     since Config may not reference Agents) and <see cref="CodeNinjaRunner" />.
    /// </summary>
    public static readonly IReadOnlyList<string> RunnerValues = ["claude", "agy", CodeNinjaRunner];
}
