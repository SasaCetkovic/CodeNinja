using System.Diagnostics;
using System.Text;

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
///     Default hook executor running 'bash -c
///     <command>
///         ' in the specified working directory,
///         streaming stdin, managing timeouts, and terminating full process trees.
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

        if (!string.IsNullOrEmpty(stdinPayload) && !stdinPayload.EndsWith('\n')) stdinPayload += "\n";

        var utf8Encoding = new UTF8Encoding(false);
        var psi = new ProcessStartInfo
        {
            FileName = "bash",
            WorkingDirectory = string.IsNullOrWhiteSpace(cwd) ? Directory.GetCurrentDirectory() : cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8Encoding,
            StandardOutputEncoding = utf8Encoding,
            StandardErrorEncoding = utf8Encoding,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);

        using var process = new Process { StartInfo = psi };

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(effectiveTimeout));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var effectiveToken = linkedCts.Token;

        try
        {
            process.Start();
        }
        catch (Exception ex)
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

        // Asynchronously stream stdin and then close it
        var writeStdinTask = Task.Run(async () =>
        {
            try
            {
                if (!string.IsNullOrEmpty(stdinPayload))
                {
                    await process.StandardInput.WriteAsync(stdinPayload.AsMemory(), effectiveToken);
                    await process.StandardInput.FlushAsync(effectiveToken);
                }
            }
            catch
            {
                // Process may exit before or while stdin is written
            }
            finally
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch
                {
                }
            }
        }, effectiveToken);

        // Read stdout and stderr to completion (EOF when process exits or is killed)
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(effectiveToken);
        }
        catch (OperationCanceledException)
        {
            if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                try
                {
                    process.Kill(true);
                }
                catch
                {
                }

                try
                {
                    await process.WaitForExitAsync(CancellationToken.None);
                }
                catch
                {
                }
            }
            else
            {
                // Caller requested cancellation
                try
                {
                    process.Kill(true);
                }
                catch
                {
                }

                try
                {
                    await writeStdinTask;
                }
                catch
                {
                }

                throw;
            }
        }

        try
        {
            await writeStdinTask;
        }
        catch
        {
        }

        sw.Stop();

        var stdout = string.Empty;
        var stderr = string.Empty;

        try
        {
            stdout = await stdoutTask;
        }
        catch
        {
        }

        try
        {
            stderr = await stderrTask;
        }
        catch
        {
        }

        if (timedOut)
        {
            var timeoutMsg = $"Hook timed out after {effectiveTimeout} seconds";
            stderr = string.IsNullOrWhiteSpace(stderr)
                ? timeoutMsg
                : $"{stderr}\n{timeoutMsg}";
        }

        return new HookProcessOutput(
            timedOut ? -1 : process.ExitCode,
            stdout,
            stderr,
            timedOut,
            sw.Elapsed
        );
    }
}