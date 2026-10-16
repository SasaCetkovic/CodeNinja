using System.Globalization;

namespace CodeNinja.Cli;

/// <summary>
///     The context meter line printed on stderr after each interactive prompt, its compact token format, and the warning
///     line with its <c>/handoff</c> offer.
/// </summary>
public static class ContextMeter
{
    /// <summary>The settings key the context warning names by default.</summary>
    private const string _WarnPercentKey = "context.warnPercent";

    /// <summary>What the warning line ends with: the offer to hand off.</summary>
    private const string _HandoffOfferSuffix = "; type /handoff to continue in a fresh session";

    /// <summary>
    ///     A compact token count: below 1000, the plain number; then <c>k</c>, then <c>M</c>. Below 10 of a unit it has one
    ///     decimal, without a trailing <c>.0</c>; otherwise it is rounded to whole units. Rounding is half away from zero,
    ///     and a count that would print as <c>1000k</c> prints in <c>M</c>: <c>850</c>, <c>1.2k</c>, <c>54k</c>, <c>262k</c>,
    ///     <c>1M</c> (999,999 and 1,048,576), <c>1.5M</c>.
    /// </summary>
    private static string FormatCompact(long tokens)
    {
        if (tokens < 1000)
        {
            return tokens.ToString(CultureInfo.InvariantCulture);
        }

        var thousands = RoundUnit(tokens / 1_000m);

        return thousands < 1000
            ? FormatUnit(thousands) + "k"
            : FormatUnit(RoundUnit(tokens / 1_000_000m)) + "M";
    }

    private static decimal RoundUnit(decimal value)
    {
        return Math.Round(value, value < 10 ? 1 : 0, MidpointRounding.AwayFromZero);
    }

    private static string FormatUnit(decimal value)
    {
        return value.ToString("0.#", CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     The meter line: <c>context 42% · 54k / 128k</c> for a provider-reported fill,
    ///     <c>
    ///         context ~42% · ~54k / 128k
    ///         (estimate)
    ///     </c>
    ///     for an estimated one, and <c>context 54k</c> or <c>context ~54k (estimate)</c> without a window.
    /// </summary>
    public static string MeterLine(ContextFill fill)
    {
        ArgumentNullException.ThrowIfNull(fill);
        var mark = fill.Estimated ? "~" : "";
        var count = mark + FormatCompact(fill.Tokens);
        var line = fill.Percent is long percent && fill.Window is int window
            ? $"context {mark}{percent.ToString(CultureInfo.InvariantCulture)}% · {count} / {FormatCompact(window)}"
            : $"context {count}";

        return fill.Estimated ? line + " (estimate)" : line;
    }

    /// <summary>
    ///     The warning line: <c>warning: the context is &lt;percent&gt;% full (&lt;settingKey&gt; is &lt;threshold&gt;)</c>
    ///     followed by <see cref="_HandoffOfferSuffix" />.
    /// </summary>
    public static string WarningLine(long percent, int threshold, string settingKey = _WarnPercentKey)
    {
        return string.Create(CultureInfo.InvariantCulture, $"warning: the context is {percent}% full ({settingKey} is {threshold}){_HandoffOfferSuffix}");
    }
}
