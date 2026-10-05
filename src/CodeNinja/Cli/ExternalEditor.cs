using System.Diagnostics;

namespace CodeNinja.Cli;

/// <summary>
/// The user's text editor, as <c>codeninja prompt edit</c> and the REPL's <c>/edit</c> launch it: <c>$VISUAL</c>, else
/// <c>$EDITOR</c>.
/// </summary>
public static class ExternalEditor
{
    /// <summary>Test seam: the shell that runs the editor; <c>/bin/sh</c> in production.</summary>
    public static string ShellPath { get; set; } = "/bin/sh";

    /// <summary>The first of <c>VISUAL</c> and <c>EDITOR</c> that is set and not whitespace; null when neither is.</summary>
    public static string? Resolve() =>
        new[] { "VISUAL", "EDITOR" }
            .Select(Environment.GetEnvironmentVariable)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    /// <summary>
    /// Runs <c>/bin/sh -c '&lt;editor&gt; "$@"' codeninja &lt;path&gt;</c> with inherited standard streams and waits for it,
    /// so an editor value with arguments (for example <c>code --wait</c>) works and the path is never re-split. Returns
    /// the editor's exit code; throws <see cref="System.ComponentModel.Win32Exception"/>,
    /// <see cref="InvalidOperationException"/> or <see cref="IOException"/> when it cannot start.
    /// </summary>
    public static int Run(string editor, string path)
    {
        Console.Out.Flush();
        Console.Error.Flush();
        var startInfo = new ProcessStartInfo(ShellPath) { UseShellExecute = false };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(editor + " \"$@\"");
        startInfo.ArgumentList.Add("codeninja");
        startInfo.ArgumentList.Add(path);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("no process was started");
        process.WaitForExit();
        return process.ExitCode;
    }
}
