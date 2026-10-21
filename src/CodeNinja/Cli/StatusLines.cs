using System.Globalization;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

/// <summary>
///     What the status pane shows of the REPL at one moment, apart from the clock: the current profile's name, the
///     requested mode, whether CodeNinja is working (anything but waiting for the user's input), the context fill, the
///     user turns in the root session's transcript and the sub-agent runs in progress.
/// </summary>
internal sealed record StatusSnapshot(string Profile, AgentMode Mode, bool Working, ContextFill Context, int Turns, int Agents);

/// <summary>
///     The status pane's two lines (<c>tmux.statusPane</c>), each ending in <c>\n</c>, with the fields joined by
///     <c>"  ·  "</c>:
///     <code>
///     Session 00:24:18  ·  Profile gpt-6.1-sol  ·  Mode edit  ·  Working
///     Context 43,210 / 128,000 tokens (33%)  ·  Turns 12  ·  Agents 2
///     </code>
///     Display-only: never in a request, the transcript, the session file or a diagnostics record.
/// </summary>
internal static class StatusLines
{
    private const string _Separator = "  ·  ";

    /// <summary>The two lines for <paramref name="snapshot" /> when the session has run for <paramref name="elapsed" />.</summary>
    public static string Format(StatusSnapshot snapshot, TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var first = string.Join(
            _Separator,
            "Session " + Clock(elapsed),
            "Profile " + DisplayText.Safe(snapshot.Profile),
            "Mode " + snapshot.Mode.ToWire(),
            snapshot.Working ? "Working" : "Idle");
        var second = string.Join(
            _Separator,
            "Context " + Context(snapshot.Context),
            "Turns " + snapshot.Turns.ToString(CultureInfo.InvariantCulture),
            "Agents " + snapshot.Agents.ToString(CultureInfo.InvariantCulture));

        return first + "\n" + second + "\n";
    }

    /// <summary>
    ///     <paramref name="elapsed" /> as <c>&lt;h&gt;:&lt;mm&gt;:&lt;ss&gt;</c>, whole seconds, with at least two digits of
    ///     hours: <c>00:24:18</c>, <c>123:04:05</c>. A negative span shows as <c>00:00:00</c>.
    /// </summary>
    public static string Clock(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}");
    }

    /// <summary>
    ///     The context fill, with the meter's semantics (<see cref="ContextFill" />) and the counts in full:
    ///     <c>43,210 / 128,000 tokens (33%)</c> for a reported fill with a window, <c>~43,210 / 128,000 tokens (~33%)</c> for
    ///     an estimated one, and <c>43,210 tokens</c> or <c>~43,210 tokens</c> without a window.
    /// </summary>
    public static string Context(ContextFill fill)
    {
        ArgumentNullException.ThrowIfNull(fill);

        var mark = fill.Estimated ? "~" : string.Empty;
        var tokens = mark + fill.Tokens.ToString("N0", CultureInfo.InvariantCulture);

        return fill.Percent is long percent && fill.Window is int window
            ? string.Create(CultureInfo.InvariantCulture, $"{tokens} / {window:N0} tokens ({mark}{percent}%)")
            : tokens + " tokens";
    }
}
