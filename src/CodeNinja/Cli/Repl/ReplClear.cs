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

        // The operator can already have a whole chat exchange before the first main prompt.
        if (Session.Transcript.Count == 0 && _chat.Room.Chat.LastId == 0 && _pendingHandoffContext is null && _goal is null && _additionalDirectories.Count == 0)
        {
            _terminal.WriteLine("Nothing to clear: this session has no messages yet.");

            return false;
        }

        var resume = _store.IsCreated ? $" /resume {DisplayText.Safe(Session.SessionId)} returns to the previous one." : "";
        await StartFreshSessionAsync(
            null,
            sessionId =>
            {
                _terminal.ClearScreen();
                _terminal.WriteLine($"Cleared: started session {sessionId} (profile '{DisplayText.Safe(CurrentProfileName)}', mode '{Mode.ToWire()}').{resume}");
            },
            cancellationToken);

        return false;
    }
}
