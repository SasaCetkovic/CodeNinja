using System.Text.Json.Serialization;

namespace CodeNinja.Config;

public record HerdrSettings(
    [property: JsonPropertyName("enabled")] bool? Enabled = null,
    [property: JsonPropertyName("metadata")] bool? Metadata = null,
    [property: JsonPropertyName("panes")] bool? Panes = null)
{
    // Strip these from harness children and hooks so their Herdr integrations cannot report into CodeNinja's pane.
    public static readonly IReadOnlyList<string> PaneVariables =
        ["HERDR_ENV", "HERDR_PANE_ID", "HERDR_BIN_PATH", "HERDR_SOCKET_PATH", "HERDR_TAB_ID", "HERDR_WORKSPACE_ID"];
}
