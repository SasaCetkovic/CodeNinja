namespace CodeNinja.Enums;

public enum ChatMemberState
{
    Idle,
    Running,

    // Keep the member on the roster so a mention can reopen its pane.
    Closed
}
