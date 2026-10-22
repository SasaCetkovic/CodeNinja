namespace CodeNinja.Enums;

/// <summary>
///     The state the interactive REPL reports to Herdr (<c>herdr pane report-agent --state</c>): <c>idle</c> at its input
///     prompt, <c>blocked</c> at an offer that waits for an answer, <c>working</c> at every other time.
/// </summary>
public enum HerdrState
{
    Working,
    Idle,
    Blocked
}
