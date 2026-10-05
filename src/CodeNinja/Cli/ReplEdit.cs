using CodeNinja.Config;

namespace CodeNinja.Cli;

/// <summary>
/// <c>/edit</c> and the REPL's editor launch: <see cref="RunEditor"/> wraps <see cref="ExternalEditor.Edit"/> in the
/// turn's Ctrl+C handling for <c>/edit</c> and <c>/handoff</c>.
/// </summary>
public partial class Repl
{
    /// <summary>
    /// <c>/edit</c>: opens <c>$VISUAL</c>, else <c>$EDITOR</c>, on a new empty <c>codeninja-prompt-&lt;guid&gt;.md</c> (mode
    /// 0600) in the temp folder and returns the saved text, trimmed, as the next input. Returns null, sending nothing,
    /// for an argument, no editor, an editor that fails or cannot start (one stderr line), a Ctrl+C while it runs, and an
    /// empty file. The file is deleted on every path.
    /// </summary>
    private string? EditPrompt(string input)
    {
        if (CommandWords(input).Length > 1)
        {
            _terminal.WriteLine("Usage: /edit");
            return null;
        }

        string? editor = ExternalEditor.Resolve();
        if (editor is null)
        {
            _terminal.WriteLine("/edit needs an editor: set $VISUAL or $EDITOR (for example, export EDITOR=nano)");
            return null;
        }

        string path = Path.Combine(Path.GetTempPath(), $"codeninja-prompt-{Guid.NewGuid()}.md");
        try
        {
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var created = new FileStream(path, options);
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
                text = File.ReadAllText(path, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).Trim();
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
    /// Runs <paramref name="editor"/> on <paramref name="path"/> through <see cref="ExternalEditor.Edit"/>. A Ctrl+C while
    /// it runs is <see cref="EditorOutcome.Cancelled"/>, as it would cancel a turn, instead of exiting CodeNinja.
    /// </summary>
    private EditorOutcome RunEditor(string editor, string path)
    {
        using var cts = new CancellationTokenSource();
        using (_terminal.RegisterTurnCancellation(cts))
        {
            return ExternalEditor.Edit(editor, path, _terminal.WriteError, cts.Token);
        }
    }
}
