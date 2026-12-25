using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace CodeNinja.Cli;

public sealed class SystemBrowserLauncher(TimeSpan? exitTimeout = null) : IBrowserLauncher
{
    private static readonly TimeSpan _defaultExitTimeout = TimeSpan.FromSeconds(5);

    public TimeSpan ExitTimeout { get; } = exitTimeout ?? _defaultExitTimeout;

    public async Task<string?> LaunchAsync(string url, CancellationToken cancellationToken)
    {
        var launcher = OperatingSystem.IsMacOS() ? "open" : "xdg-open";

        // Redirect all streams so an inheriting browser can't block CodeNinja.
        // exec keeps the launcher's own exit code, and a missing launcher exits 127.
        var startInfo = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("exec \"$0\" \"$1\" </dev/null >/dev/null 2>&1");
        startInfo.ArgumentList.Add(launcher);
        startInfo.ArgumentList.Add(url);

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return $"{launcher} could not start: {ex.Message}";
        }

        if (process is null)
        {
            return $"{launcher} could not start";
        }

        using (process)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(ExitTimeout);
            try
            {
                await process.WaitForExitAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The launcher may stay open even after the browser starts.
                return null;
            }

            return process.ExitCode == 0
                ? null
                : string.Create(CultureInfo.InvariantCulture, $"{launcher} exited with code {process.ExitCode}");
        }
    }
}
