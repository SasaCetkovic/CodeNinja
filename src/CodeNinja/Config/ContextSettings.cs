using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Settings of the context display and automatic handoff (<c>context.*</c>). <c>WarnPercent</c>
///     (<c>context.warnPercent</c>) is the fill, in percent of the current profile's <c>contextWindow</c>, at which the REPL
///     prints one warning line: an integer from 1 to 100, <see cref="DefaultWarnPercent" /> when unset. The warning re-arms
///     once the fill drops below it. <c>HandoffPercent</c> (<c>context.handoffPercent</c>, 1 to 100,
///     <see cref="DefaultHandoffPercent" /> when unset) is the fill above which a one-shot run hands off to a fresh session
///     after a model round; the fill must also have grown past the session's starting fill (the first provider-reported
///     prompt tokens of the startup session or of the fresh session after a handoff), so a session that already starts
///     over the threshold hands off only once it grows. <c>MaxHandoffs</c> (<c>context.maxHandoffs</c>, 0 to 100,
///     <see cref="DefaultMaxHandoffs" /> when unset) is how many times one run may hand off. Once the run has used them up,
///     the threshold no longer hands off and the run continues in its current session (<c>0</c> turns the threshold handoff
///     off), while a too-long rejection at the limit ends the run with code 1. They are global settings that apply to every
///     profile; layers merge key by key.
/// </summary>
public record ContextSettings([property: JsonPropertyName("warnPercent")] int? WarnPercent = null, [property: JsonPropertyName("handoffPercent")] int? HandoffPercent = null, [property: JsonPropertyName("maxHandoffs")] int? MaxHandoffs = null)
{
    /// <summary>
    ///     The fill, in percent, that prints the context warning when <c>context.warnPercent</c> is unset.
    /// </summary>
    public const int DefaultWarnPercent = 60;

    /// <summary>
    ///     The fill, in percent, above which a one-shot run hands off when <c>context.handoffPercent</c> is unset.
    /// </summary>
    public const int DefaultHandoffPercent = 80;

    /// <summary>
    ///     The automatic handoffs one one-shot run may make when <c>context.maxHandoffs</c> is unset; at the limit the
    ///     threshold no longer hands off, and a too-long rejection ends the run.
    /// </summary>
    public const int DefaultMaxHandoffs = 3;
}
