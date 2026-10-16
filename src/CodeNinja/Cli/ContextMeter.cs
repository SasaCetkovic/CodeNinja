using System.Globalization;
using CodeNinja.Providers;

namespace CodeNinja.Cli;

/// <summary>
///     How full the model's context is (FR26): <see cref="Tokens" />, either the provider-reported prompt tokens of the last
///     root-session request or, when <see cref="Estimated" />, CodeNinja's estimate of every context part; the current
///     profile's <see cref="Window" /> (<c>contextWindow</c>), null when it has none; and <see cref="Percent" />.
///     Display-only: it never reaches a request, the transcript, the session file or a diagnostics record.
/// </summary>
public sealed record ContextFill(long Tokens, bool Estimated, int? Window)
{
    /// <summary>
    ///     <c>floor(Tokens * 100 / Window)</c>; null without a positive window. It may exceed 100.
    /// </summary>
    public long? Percent => Window is int window and > 0
        ? (long)decimal.Floor(Math.Max(0, Tokens) * 100m / window)
        : null;

    /// <summary>
    ///     The fill from <paramref name="reportedPromptTokens" /> when the provider reported them, otherwise from
    ///     <paramref name="estimate" />, which is only called then.
    /// </summary>
    public static ContextFill Of(long? reportedPromptTokens, int? window, Func<long> estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);

        return reportedPromptTokens is long reported
            ? new ContextFill(reported, false, window)
            : new ContextFill(estimate(), true, window);
    }
}

/// <summary>
///     The context meter line printed on stderr after each interactive prompt, its compact token format, and the warning
///     line with its <c>/handoff</c> offer.
/// </summary>
public static class ContextMeter
{
    /// <summary>The settings key the context warning names by default.</summary>
    private const string _WarnPercentKey = "context.warnPercent";

    /// <summary>What the warning line ends with: the offer to hand off (FR28).</summary>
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

/// <summary>
///     Warns once each time the fill crosses a threshold: it starts armed, a fill at or above the threshold while armed
///     warns and disarms it, and a fill below the threshold re-arms it. It takes any threshold, so one latch per setting
///     (<c>context.warnPercent</c>). The REPL's prompt loop evaluates each fill; the
///     REPL also calls <see cref="Rearm" /> for a resumed session and after a <c>/profile</c> switch that puts the fill below
///     the threshold (through the new profile's window or, for an estimated fill, its prompt), never warning there.
/// </summary>
public sealed class ContextWarningLatch
{
    /// <summary>Whether the next fill at or above the threshold warns.</summary>
    public bool IsArmed { get; private set; } = true;

    /// <summary>
    ///     Evaluates one fill and returns whether to print the warning now.
    /// </summary>
    public bool ShouldWarn(long percent, int threshold)
    {
        if (percent < threshold)
        {
            IsArmed = true;

            return false;
        }

        if (!IsArmed)
        {
            return false;
        }

        IsArmed = false;

        return true;
    }

    /// <summary>
    ///     Arms the latch again, as for a resumed session or a <c>/profile</c> switch that puts the fill below the threshold.
    /// </summary>
    public void Rearm()
    {
        IsArmed = true;
    }
}

/// <summary>
///     The provider-reported prompt tokens (<see cref="ProviderCallRecord.InputTokens" />) of the most recent request that
///     reported them, and of the first one since the start or the last reset. Every session switch resets it, so
///     <see cref="First" /> is the session's starting fill. Only the root session's pipelines record into it, never a
///     sub-agent's. Thread-safe.
/// </summary>
public sealed class PromptTokenTracker
{
    private readonly Lock _lock = new();
    private long? _first;
    private long? _last;

    /// <summary>The last reported prompt tokens; null when no request reported them since the start or the last reset.</summary>
    public long? Last
    {
        get
        {
            lock (_lock)
            {
                return _last;
            }
        }
    }

    /// <summary>
    ///     The first reported prompt tokens since the start or the last reset, which is the session's starting fill; null
    ///     when no request reported them since then.
    /// </summary>
    public long? First
    {
        get
        {
            lock (_lock)
            {
                return _first;
            }
        }
    }

    /// <summary>
    ///     Keeps <paramref name="record" />'s input tokens when it has them, as <see cref="Last" /> and, when it is still
    ///     unset, as <see cref="First" />; a record without them changes nothing.
    /// </summary>
    public void Record(ProviderCallRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.InputTokens is long tokens)
        {
            lock (_lock)
            {
                _last = tokens;
                _first ??= tokens;
            }
        }
    }

    /// <summary>Forgets the last and the first value, as for a resumed or a fresh session.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _last = null;
            _first = null;
        }
    }
}
