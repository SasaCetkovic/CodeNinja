using CodeNinja.Tools;

namespace CodeNinja.Cli;

/// <summary>
///     <c>/clear</c>: drops the conversation by switching to a fresh session with an empty history, through the same
///     switch as <c>/handoff</c>'s fresh session but without a handoff file, links between the session files, a model
///     request or the goal. Its session chat starts empty, even when a handoff carried the old one. The old session file
///     stays exactly as it was, so <c>/resume &lt;old id&gt;</c> returns to it. An interactive terminal's screen is cleared
///     once the switch commits.
/// </summary>
public partial class Repl
{
    /// <returns>False: the session goes on.</returns>
    private async Task<bool> ClearCommandAsync(CommandInput input, CancellationToken cancellationToken)
    {
        if (input.Words.Length > 1)
        {
            _terminal.WriteLine("Usage: /clear");

            return false;
        }

        // A session /handoff just started has no messages, but its first prompt would carry the handoff block and the
        // goal; the handoff file stays, so it can be used again.
        if (Session.Transcript.Count == 0 && _pendingHandoffContext is null && _goal is null && _additionalDirectories.Count == 0)
        {
            _terminal.WriteLine("Nothing to clear: this session has no messages yet.");

            return false;
        }

        var previousId = Session.SessionId;
        await StartFreshSessionAsync(
            null,
            sessionId =>
            {
                _terminal.ClearScreen();
                _terminal.WriteLine($"Cleared: started session {sessionId} (profile '{DisplayText.Safe(CurrentProfileName)}', mode '{Mode.ToWire()}'). /resume {DisplayText.Safe(previousId)} returns to the previous one.");
            },
            cancellationToken);

        return false;
    }
}
