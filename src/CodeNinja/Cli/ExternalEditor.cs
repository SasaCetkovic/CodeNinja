using System.ComponentModel;
using System.Diagnostics;

namespace CodeNinja.Cli;

public static class ExternalEditor
{
    private const string _ShellPath = "/bin/sh";

    public static string? Resolve(string? variable)
    {
        var first = variable == EditorSettings.Visual ? EditorSettings.Visual : EditorSettings.Editor;
        var second = first == EditorSettings.Visual ? EditorSettings.Editor : EditorSettings.Visual;

        return new[] { first, second }
            .Select(Environment.GetEnvironmentVariable)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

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

    // The shell must parse editor arguments (e.g. code --wait) but keep the path as one argument via "$@".
    private static int Run(string editor, string path)
    {
        Console.Out.Flush();
        Console.Error.Flush();
        var startInfo = new ProcessStartInfo(_ShellPath) { UseShellExecute = false };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(editor + " \"$@\"");
        startInfo.ArgumentList.Add("codeninja");
        startInfo.ArgumentList.Add(path);

        return Process.Run(startInfo).ExitCode;
    }
}
