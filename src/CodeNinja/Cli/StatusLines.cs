using System.Globalization;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

internal sealed record StatusSnapshot(string Profile, AgentMode Mode, bool Working, ContextFill Context, int Turns, int Agents);

// Keep pane updates out of model requests, transcripts and diagnostics.
internal static class StatusLines
{
    private const string _Separator = "  ·  ";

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

    // TimeSpan.Hours would wrap at 24 in long-running sessions.
    public static string Clock(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}");
    }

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
