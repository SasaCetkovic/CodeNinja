using System.Diagnostics;

namespace CodeNinja.Hooks;

public interface IHookProcessExecutor
{
    Task<HookProcessOutput> ExecuteAsync(
        string command,
        string cwd,
        string stdinPayload,
        int? timeoutSeconds,
        CancellationToken cancellationToken = default);
}

public class DefaultHookProcessExecutor : IHookProcessExecutor
{
    public const int DefaultTimeoutSeconds = 60;

    public async Task<HookProcessOutput> ExecuteAsync(
        string command,
        string cwd,
        string stdinPayload,
        int? timeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        var effectiveTimeout = timeoutSeconds.HasValue && timeoutSeconds.Value > 0
            ? timeoutSeconds.Value
            : DefaultTimeoutSeconds;

        if (!string.IsNullOrEmpty(stdinPayload) && !stdinPayload.EndsWith('\n'))
        {
            stdinPayload += "\n";
        }

        ProcessRunResult run;
        try
        {
            // A missing bash on PATH should count as a hook startup failure.
            var startInfo = ShellStartInfo(command, cwd);
            var standardInput = string.IsNullOrEmpty(stdinPayload) ? null : ProcessRunner.Utf8NoBom.GetBytes(stdinPayload);
            var options = new ProcessRunOptions(TimeSpan.FromSeconds(effectiveTimeout), StandardInput: standardInput);
            run = await ProcessRunner.RunAsync(startInfo, options, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();

            return new HookProcessOutput(
                -1,
                string.Empty,
                ex.Message,
                TimedOut: false,
                stopwatch.Elapsed,
                ex);
        }

        stopwatch.Stop();

        return new HookProcessOutput(
            run.TimedOut ? -1 : run.ExitCode,
            run.StandardOutput,
            run.TimedOut ? WithTimeoutMessage(run.StandardError, effectiveTimeout) : run.StandardError,
            run.TimedOut,
            stopwatch.Elapsed);
    }

    private static ProcessStartInfo ShellStartInfo(string command, string cwd)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ExecutablePaths.Require(ExecutablePaths.Bash),
            WorkingDirectory = string.IsNullOrWhiteSpace(cwd) ? Directory.GetCurrentDirectory() : cwd,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(command);

        // Inside Herdr the pane's variables would make a hook's own Herdr integration report into CodeNinja's pane.
        foreach (var variable in HerdrSettings.PaneVariables)
        {
            startInfo.Environment.Remove(variable);
        }

        return startInfo;
    }

    private static string WithTimeoutMessage(string stderr, int timeoutSeconds)
    {
        var timeoutMessage = $"Hook timed out after {timeoutSeconds} seconds";

        return string.IsNullOrWhiteSpace(stderr)
            ? timeoutMessage
            : $"{stderr}\n{timeoutMessage}";
    }
}
