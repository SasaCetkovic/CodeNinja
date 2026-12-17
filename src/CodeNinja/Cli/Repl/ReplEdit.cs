using System.Text;

namespace CodeNinja.Cli;

/// <summary>
///     Ctrl+G and the REPL's editor launch: <see cref="EditText" /> is the line editor's editor hook, and
///     <see cref="RunEditor" /> wraps <see cref="ExternalEditor.Edit" /> in the turn's Ctrl+C handling for Ctrl+G and
///     <c>/handoff</c>.
/// </summary>
public partial class Repl
{
    /// <summary>
    ///     Ctrl+G: opens the editor <c>editor.variable</c> chooses (<see cref="ExternalEditor.Resolve" />) on a new
    ///     <c>codeninja-prompt-&lt;guid&gt;.md</c> (mode 0600) in the temp folder holding <paramref name="initial" />, the
    ///     text typed so far, and returns the saved text, trimmed, as the line. Returns null, so the typed text stays, for
    ///     no editor, an editor that fails or cannot start (one stderr line), a Ctrl+C while it runs, and an empty file. The
    ///     file is deleted on every path.
    /// </summary>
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

    /// <summary>
    ///     Runs <paramref name="editor" /> on <paramref name="path" /> through <see cref="ExternalEditor.Edit" />. A Ctrl+C while
    ///     it runs is <see cref="EditorOutcome.Canceled" />, as it would cancel a turn, instead of exiting CodeNinja.
    /// </summary>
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
