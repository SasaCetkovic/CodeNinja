using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Settings of the tmux panes (<c>tmux.*</c>). <c>Enabled</c> (<c>tmux.enabled</c>) gives each sub-agent its own pane
///     showing its live output, and the interactive REPL a session chat pane, when CodeNinja runs inside tmux (or psmux).
///     <c>StatusPane</c> (<c>tmux.statusPane</c>) gives the interactive REPL a two-line status strip at the bottom of its
///     window, independent of <c>Enabled</c>. Both are off when unset and read once, when the session starts.
/// </summary>
public record TmuxSettings(
    [property: JsonPropertyName("enabled")] bool? Enabled = null,
    [property: JsonPropertyName("statusPane")] bool? StatusPane = null);
