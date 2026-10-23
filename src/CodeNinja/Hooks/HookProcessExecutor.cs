using System.Diagnostics;

namespace CodeNinja.Hooks;

/// <summary>
///     Interface for subprocess execution of hook commands.
/// </summary>
public interface IHookProcessExecutor
{
    Task<HookProcessOutput> ExecuteAsync(
        string command,
        string cwd,
        string stdinPayload,
        int? timeoutSeconds,
        CancellationToken cancellationToken = default);
}

/// <summary>
///     Default hook executor: runs <c>bash -c &lt;command&gt;</c> in the given working directory through
///     <see cref="ProcessRunner" />, with the payload on stdin, each output stream capped at
///     <see cref="ProcessRunner.DefaultMaxCapturedChars" /> characters, and the whole process tree killed on timeout or
///     cancellation; after the shell exits or is killed, its output is read for at most <see cref="ProcessRunner.ReaderGrace" />.
/// </summary>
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
            // Inside the try: a bash that is not on PATH fails the hook like one that cannot start.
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

    /// <summary>
    ///     <c>bash -c &lt;command&gt;</c> (bash from <c>PATH</c>, <see cref="ExecutablePaths" />) in <paramref name="cwd" />,
    ///     or in the current directory when it is blank, without Herdr's pane variables
    ///     (<see cref="HerdrSettings.PaneVariables" />).
    /// </summary>
    /// <exception cref="System.ComponentModel.Win32Exception">bash is not on <c>PATH</c>.</exception>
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

    /// <summary>The timeout message, on a line of its own after any stderr.</summary>
    private static string WithTimeoutMessage(string stderr, int timeoutSeconds)
    {
        var timeoutMessage = $"Hook timed out after {timeoutSeconds} seconds";

        return string.IsNullOrWhiteSpace(stderr)
            ? timeoutMessage
            : $"{stderr}\n{timeoutMessage}";
    }
}
