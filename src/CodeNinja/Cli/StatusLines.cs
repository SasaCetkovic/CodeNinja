using System.Globalization;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

internal sealed record StatusSnapshot(
    string Profile,
    AgentMode Mode,
    bool Working,
    ContextFill Context,
    int Turns,
    int Agents,
    GitSummary? Git = null);

// Keep pane updates out of model requests, transcripts and diagnostics.
internal static class StatusLines
{
    private const string _Separator = "  ·  ";

    public static string Format(StatusSnapshot snapshot, TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var clock = Clock(elapsed);
        var profile = DisplayText.Safe(snapshot.Profile);
        var mode = snapshot.Mode.ToWire();
        var state = snapshot.Working ? "Working" : "Idle";
        var context = "Context " + Context(snapshot.Context);
        var turns = "Turns " + snapshot.Turns.ToString(CultureInfo.InvariantCulture);
        var agents = "Agents " + snapshot.Agents.ToString(CultureInfo.InvariantCulture);

        // Fit a typical frame in 80 columns. Clip long profile and branch names independently, never the count behind them.
        if (snapshot.Git is { } git)
        {
            var changes = "Changes " + git.Changes.ToString(CultureInfo.InvariantCulture);
            return string.Join(" · ", clock, mode, state, turns, agents, profile) + "\n" +
                   string.Join(" · ", context, changes, "Git " + DisplayText.Safe(git.Branch)) + "\n";
        }

        return string.Join(_Separator, "Session " + clock, "Profile " + profile, "Mode " + mode, state) + "\n" +
               string.Join(_Separator, context, turns, agents) + "\n";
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
