namespace CodeNinja.Enums;

/// <summary>
///     Whether a tmux pane's process still runs: alive, dead (the process exited and the pane remains, with
///     <c>remain-on-exit</c>) or gone (the pane closed with its process, or tmux could not tell).
/// </summary>
public enum TmuxPaneState
{
    Alive,
    Dead,
    Gone
}
