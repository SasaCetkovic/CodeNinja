using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Settings of the Herdr reports (<c>herdr.*</c>). <c>Enabled</c> (<c>herdr.enabled</c>) lets the interactive REPL
///     report its state (working, idle, blocked at an offer) to the Herdr pane it runs in, when the <c>HERDR_*</c>
///     variables say it runs inside Herdr. On when unset, and read once, when the session starts.
/// </summary>
public record HerdrSettings([property: JsonPropertyName("enabled")] bool? Enabled = null)
{
    /// <summary>
    ///     The variables Herdr sets in its panes. A process CodeNinja starts for a harness child or a hook does not get them,
    ///     so its own Herdr integration (Claude's hooks, for example) cannot report into CodeNinja's pane; the shell tool's
    ///     commands keep them.
    /// </summary>
    public static readonly IReadOnlyList<string> PaneVariables =
        ["HERDR_ENV", "HERDR_PANE_ID", "HERDR_BIN_PATH", "HERDR_SOCKET_PATH", "HERDR_TAB_ID", "HERDR_WORKSPACE_ID"];
}
