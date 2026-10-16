using System.Diagnostics;
using CodeNinja.Config;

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
        var sw = Stopwatch.StartNew();

        var effectiveTimeout = timeoutSeconds.HasValue && timeoutSeconds.Value > 0
            ? timeoutSeconds.Value
            : DefaultTimeoutSeconds;

        if (!string.IsNullOrEmpty(stdinPayload) && !stdinPayload.EndsWith('\n'))
        {
            stdinPayload += "\n";
        }

        var psi = new ProcessStartInfo
        {
            FileName = "bash",
            WorkingDirectory = string.IsNullOrWhiteSpace(cwd) ? Directory.GetCurrentDirectory() : cwd,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);

        ProcessRunResult run;
        try
        {
            run = await ProcessRunner.RunAsync(psi,
                new ProcessRunOptions(TimeSpan.FromSeconds(effectiveTimeout),
                    StandardInput: string.IsNullOrEmpty(stdinPayload) ? null : ProcessRunner.Utf8NoBom.GetBytes(stdinPayload)),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();

            return new HookProcessOutput(
                -1,
                string.Empty,
                ex.Message,
                false,
                sw.Elapsed,
                ex
            );
        }

        sw.Stop();

        var stderr = run.StandardError;
        if (run.TimedOut)
        {
            var timeoutMsg = $"Hook timed out after {effectiveTimeout} seconds";
            stderr = string.IsNullOrWhiteSpace(stderr)
                ? timeoutMsg
                : $"{stderr}\n{timeoutMsg}";
        }

        return new HookProcessOutput(
            run.TimedOut ? -1 : run.ExitCode,
            run.StandardOutput,
            stderr,
            run.TimedOut,
            sw.Elapsed
        );
    }
}
