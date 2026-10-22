namespace CodeNinja.Enums;

/// <summary>
///     A session chat member's state as the roster line shows it: running (a root turn, a child's run), idle, or closed (an
///     interactive claude child whose pane was closed while it was idle; a mention reopens it).
/// </summary>
public enum ChatMemberState
{
    Idle,
    Running,
    Closed
}
