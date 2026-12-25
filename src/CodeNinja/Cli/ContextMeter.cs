using System.Globalization;

namespace CodeNinja.Cli;

public static class ContextMeter
{
    private const string _WarnPercentKey = "context.warnPercent";

    private const string _HandoffOfferSuffix = "; type /handoff to continue in a fresh session";

    private static string FormatCompact(long tokens)
    {
        if (tokens < 1000)
        {
            return tokens.ToString(CultureInfo.InvariantCulture);
        }

        // Choose the unit after rounding so 999,999 displays as 1M rather than 1000k.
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

    public static string WarningLine(long percent, int threshold, string settingKey = _WarnPercentKey)
    {
        return string.Create(CultureInfo.InvariantCulture, $"warning: the context is {percent}% full ({settingKey} is {threshold}){_HandoffOfferSuffix}");
    }
}
