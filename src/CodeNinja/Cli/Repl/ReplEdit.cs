using System.Text;

namespace CodeNinja.Cli;

public partial class Repl
{
    // Return null on failure, cancellation or an empty edit so the line editor keeps the original text.
    private string? EditText(string initial)
    {
        var editor = ExternalEditor.Resolve(_settings.Editor?.Variable);
        if (editor is null)
        {
            _terminal.WriteLine("Ctrl+G needs an editor: set $EDITOR or $VISUAL (for example, export EDITOR=nano)");

            return null;
        }

        var path = Path.Combine(Path.GetTempPath(), $"codeninja-prompt-{Guid.NewGuid()}.md");
        try
        {
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                using var created = new FileStream(path, options);
                using var writer = new StreamWriter(created, new UTF8Encoding(false));
                writer.Write(initial);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _terminal.WriteError(DisplayText.Safe($"cannot create '{path}': {ex.Message}"));

                return null;
            }

            if (RunEditor(editor, path) != EditorOutcome.Saved)
            {
                return null;
            }

            string text;
            try
            {
                text = File.ReadAllText(path, new UTF8Encoding(false)).Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _terminal.WriteError(DisplayText.Safe($"cannot read '{path}': {ex.Message}"));

                return null;
            }

            if (text.Length == 0)
            {
                _terminal.WriteLine("Nothing sent: the edited prompt is empty.");
                return null;
            }

            return text;
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: the file is in the temp folder and readable only by this user.
            }
        }
    }

    // Ctrl+C should cancel the edit without exiting CodeNinja.
    private EditorOutcome RunEditor(string editor, string path)
    {
        using var pause = _terminal.PauseActivity();
        using var cts = new CancellationTokenSource();
        using (_terminal.RegisterTurnCancellation(cts))
        {
            return ExternalEditor.Edit(editor, path, _terminal.WriteError, cts.Token);
        }
    }
}
