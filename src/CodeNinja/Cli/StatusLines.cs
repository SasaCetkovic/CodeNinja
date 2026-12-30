using System.Globalization;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

internal sealed record StatusSnapshot(
    string Profile,
    string? Model,
    string? Effort,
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
        var profile = DisplayText.Safe(snapshot.Model is { } model ? $"{snapshot.Profile} ({model})" : snapshot.Profile);
        var effort = "Effort " + DisplayText.Safe(snapshot.Effort ?? "provider default");
        var mode = snapshot.Mode.ToWire();
        var state = snapshot.Working ? "Working" : "Idle";
        var context = "Context " + Context(snapshot.Context);
        var turns = "Turns " + snapshot.Turns.ToString(CultureInfo.InvariantCulture);
        var agents = "Agents " + snapshot.Agents.ToString(CultureInfo.InvariantCulture);

        // Clip long profile, model and branch names before losing the effort or counts.
        if (snapshot.Git is { } git)
        {
            var changes = "Changes " + git.Changes.ToString(CultureInfo.InvariantCulture);
            return string.Join(" · ", clock, mode, state, turns, agents, effort, profile) + "\n" +
                   string.Join(" · ", context, changes, " " + DisplayText.Safe(git.Branch)) + "\n";
        }

        return string.Join(_Separator, "Session " + clock, "Mode " + mode, state, effort, "Profile " + profile) + "\n" +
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

        return fill.Percent.HasValue && fill.Window.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{tokens} / {fill.Window:N0} tokens ({mark}{fill.Percent}%)")
            : tokens + " tokens";
    }
}
