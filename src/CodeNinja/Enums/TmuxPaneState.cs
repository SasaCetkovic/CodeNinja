namespace CodeNinja.Enums;

// With remain-on-exit, a dead pane still exists. Gone also covers a failed tmux lookup.
public enum TmuxPaneState
{
    Alive,
    Dead,
    Gone
}
