namespace CodeNinja.Cli;

public partial class Repl
{
    private void ConfigureCoordination(ChatRoom room)
    {
        room.CoordinatedFiles = MutationRoom.Open(_projectRoot, room.Claims.Owner);
        if (!_harness.VerifyEnabled || _toolSettings.Verify?.Solution is not { } solution) return;

        try
        {
            var batch = new VerifyBatch(_projectRoot, solution, _sensitiveFiles, room.CoordinatedFiles, Progress);
            room.Verification = new VerifySession(room, _projectRoot, _sessionFolder, batch, LogChat);
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException)
        {
            // Switching sessions has already committed. Leave the room usable but don't run an unsafe recipe.
            LogChat("verifyUnavailable", null, null, ex.GetType().Name);
        }

        void Progress(string message)
        {
            if (room.Chat.IsClosed) return;
            LogChat("verifyProgress", null, null, message);
            if (_terminal.IsInteractive) _terminal.WriteLine("Verify: " + message);
        }
    }
}
