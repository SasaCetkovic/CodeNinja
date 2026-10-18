using System.ComponentModel;
using System.Diagnostics;

namespace CodeNinja.Cli;

/// <summary>
///     The user's text editor, as <c>codeninja prompt edit</c> and the REPL's Ctrl+G and <c>/handoff</c> launch it: the
///     variable <c>editor.variable</c> names (<c>$EDITOR</c> by default), else the other of <c>$EDITOR</c> and
///     <c>$VISUAL</c>. <see cref="Edit" /> is the one launch and its reporting for every editor path.
/// </summary>
public static class ExternalEditor
{
    /// <summary>The shell that runs the editor command.</summary>
    private const string _ShellPath = "/bin/sh";

    /// <summary>
    ///     The value of <c>VISUAL</c> when <paramref name="variable" /> (<c>editor.variable</c>) is exactly
    ///     <see cref="EditorSettings.Visual" />, else of <c>EDITOR</c> (any other value, null included, means
    ///     <see cref="EditorSettings.DefaultVariable" />); then of the other one, whichever is first set and not whitespace;
    ///     null when neither is.
    /// </summary>
    public static string? Resolve(string? variable)
    {
        var first = variable == EditorSettings.Visual ? EditorSettings.Visual : EditorSettings.Editor;
        var second = first == EditorSettings.Visual ? EditorSettings.Editor : EditorSettings.Visual;

        return new[] { first, second }
            .Select(Environment.GetEnvironmentVariable)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    /// <summary>
    ///     Runs <paramref name="editor" /> on <paramref name="path" /> and waits for it. An editor that cannot start prints
    ///     <c>cannot start editor '&lt;editor&gt;': &lt;message&gt;</c> to <paramref name="error" /> and is
    ///     <see cref="EditorOutcome.Failed" />; otherwise, when <paramref name="canceled" /> was requested while it ran, it is
    ///     <see cref="EditorOutcome.Canceled" /> with no exit-code line; a non-zero exit prints
    ///     <c>editor '&lt;editor&gt;' exited with code &lt;n&gt;</c> and is <see cref="EditorOutcome.Failed" />. Each line
    ///     goes through <see cref="DisplayText.Safe" />.
    /// </summary>
    public static EditorOutcome Edit(string editor, string path, Action<string> error, CancellationToken canceled = default)
    {
        ArgumentNullException.ThrowIfNull(error);
        int exitCode;
        try
        {
            exitCode = Run(editor, path);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            error(DisplayText.Safe($"cannot start editor '{editor}': {ex.Message}"));

            return EditorOutcome.Failed;
        }

        if (canceled.IsCancellationRequested)
        {
            return EditorOutcome.Canceled;
        }

        if (exitCode != 0)
        {
            error(DisplayText.Safe($"editor '{editor}' exited with code {exitCode}"));

            return EditorOutcome.Failed;
        }

        return EditorOutcome.Saved;
    }

    /// <summary>
    ///     Runs <c>/bin/sh -c '&lt;editor&gt; "$@"' codeninja &lt;path&gt;</c> with inherited standard streams and waits for it,
    ///     so an editor value with arguments (for example <c>code --wait</c>) works and the path is never re-split. Returns
    ///     the editor's exit code; throws <see cref="Win32Exception" />, <see cref="InvalidOperationException" /> or
    ///     <see cref="IOException" /> when it cannot start.
    /// </summary>
    private static int Run(string editor, string path)
    {
        Console.Out.Flush();
        Console.Error.Flush();
        var startInfo = new ProcessStartInfo(_ShellPath) { UseShellExecute = false };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(editor + " \"$@\"");
        startInfo.ArgumentList.Add("codeninja");
        startInfo.ArgumentList.Add(path);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("no process was started");
        process.WaitForExit();

        return process.ExitCode;
    }
}
