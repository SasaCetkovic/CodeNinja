using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    // Start a new session rather than truncating the old one so /resume can recover it.
    private async Task<bool> ClearCommandAsync(CommandInput input, CancellationToken cancellationToken)
    {
        if (input.Words.Length > 1)
        {
            _terminal.WriteLine("Usage: /clear");

            return false;
        }

        // An empty transcript can still have pending handoff context, a goal or extra write access.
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
