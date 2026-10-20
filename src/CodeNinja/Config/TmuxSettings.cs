using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Settings of the sub-agent tmux panes (<c>tmux.*</c>). <c>Enabled</c> (<c>tmux.enabled</c>) gives each sub-agent its
///     own pane showing its live output when CodeNinja runs inside tmux (or psmux); off when unset. It is read once, when
///     the session starts.
/// </summary>
public record TmuxSettings([property: JsonPropertyName("enabled")] bool? Enabled = null);
