using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;

namespace CodeNinja.Config;

// Unless the process is killed, keep draining output past the capture limit so a full pipe cannot block it.
public sealed record ProcessRunOptions(
    TimeSpan? Timeout = null,
    int MaxCapturedChars = ProcessRunner.DefaultMaxCapturedChars,
    bool MergeOutput = false,
    ReadOnlyMemory<byte>? StandardInput = null,
    Func<string, ValueTask>? OnStdoutLine = null,
    Func<string, ValueTask>? OnStderrLine = null,
    bool KillWhenCapped = false)
{
    // Chunk readers call this on either pipe, even after capture stops. Only signal activity here; never block.
    internal Action? OnOutputActivity { get; init; }
    internal Action? OnStarted { get; init; }
    internal int TailChars { get; init; }
    internal bool ReportCancellation { get; init; }
}

public sealed record ProcessRunResult(
    int? ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    bool StdoutCapped,
    bool StderrCapped)
{
    internal bool Canceled { get; init; }
    internal bool CleanupIncomplete { get; init; }
    internal string? StartFailure { get; init; }
}

public static class ProcessRunner
{
    public const int DefaultMaxCapturedChars = 1_000_000;

    // A background grandchild can hold a pipe open indefinitely after the child exits.
    public static readonly TimeSpan ReaderGrace = TimeSpan.FromSeconds(1);

    public static readonly UTF8Encoding Utf8NoBom = new(false);

    public static async Task<ProcessRunResult> RunAsync(ProcessStartInfo startInfo, ProcessRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        options ??= new ProcessRunOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxCapturedChars);
        ArgumentOutOfRangeException.ThrowIfNegative(options.TailChars);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.TailChars, options.MaxCapturedChars);
        if (cancellationToken.IsCancellationRequested)
        {
            if (options.ReportCancellation)
            {
                return new ProcessRunResult(null, "", "", false, false, false) { Canceled = true };
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.StandardOutputEncoding ??= Utf8NoBom;
        startInfo.StandardErrorEncoding ??= Utf8NoBom;

        // CancelAfter can reject the timeout. Check it before starting a child we would then leave running.
        using var timer = new CancellationTokenSource();
        if (options.Timeout is { } timeout)
        {
            timer.CancelAfter(timeout);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex) when (options.ReportCancellation)
        {
            // Identify launch failure here, not by exception type after the process has started.
            return new ProcessRunResult(null, "", "", false, false, false) { StartFailure = ex.Message };
        }

        // DrainAsync owns disposal because pipe operations can outlive this call.
        var abandon = new CancellationTokenSource();
        var run = new Run(process, options.OnOutputActivity);
        var stdout = new Capture(options.MaxCapturedChars, options.TailChars);
        var stderr = options.MergeOutput ? stdout : new Capture(options.MaxCapturedChars, options.TailChars);
        var pending = Task.WhenAll(
            run.PumpAsync(process.StandardOutput, stdout, options.OnStdoutLine, options.KillWhenCapped, abandon.Token),
            run.PumpAsync(process.StandardError, stderr, options.OnStderrLine, killWhenCapped: false, abandon.Token),
            WriteInputAsync(process, options.StandardInput, abandon.Token));

        // Keep synchronous termination on Cancel() for existing callers. Callers needing a cleanup receipt
        // instead issue a single tracked kill below, outside the canceling thread.
        using var cancelRegistration = options.ReportCancellation ? default : cancellationToken.Register(static state => KillTree((Process)state!), process);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);

        // A start notification must never prevent reaping the process or draining its pipes.
        try
        {
            options.OnStarted?.Invoke();
        }
        catch
        {
        }

        var interrupted = false;
        var reaped = true;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
            if (options.ReportCancellation)
            {
                reaped = await KillAndReapAsync(process);
            }
            else
            {
                KillTree(process);
                pending = Task.WhenAll(pending, process.WaitForExitAsync(abandon.Token));
            }
        }

        var drained = await DrainAsync(pending, abandon);
        if (interrupted && !options.ReportCancellation)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        run.CallbackFailure?.Throw();
        var canceled = options.ReportCancellation && cancellationToken.IsCancellationRequested;
        return new ProcessRunResult(
            interrupted || canceled ? null : process.ExitCode,
            stdout.Text(),
            options.MergeOutput ? string.Empty : stderr.Text(),
            interrupted && !canceled,
            stdout.Capped,
            stderr.Capped)
        {
            Canceled = canceled,
            CleanupIncomplete = !reaped || !drained
        };
    }

    private static async Task<bool> KillAndReapAsync(Process process)
    {
        // The parent can close both pipes before exiting. A drained pipe is not evidence of exit.
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var killed = await Task.Run(() => KillTree(process), grace.Token).WaitAsync(grace.Token);
            await process.WaitForExitAsync(grace.Token);
            return killed;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool KillTree(Process process)
    {
        try
        {
            process.Kill(true);
            return true;
        }
        catch (Exception)
        {
            // An exit race or a descendant we could not terminate. Don't certify cleanup in either case.
            return false;
        }
    }

    private static async Task WriteInputAsync(Process process, ReadOnlyMemory<byte>? input, CancellationToken abandon)
    {
        try
        {
            if (input is { Length: > 0 } bytes)
            {
                var stream = process.StandardInput.BaseStream;
                await stream.WriteAsync(bytes, abandon);
                await stream.FlushAsync(abandon);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // A child can exit before consuming stdin. Its output is still useful.
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // A process that already exited may have closed its end of the pipe.
            }
        }
    }

    private static async Task<bool> DrainAsync(Task pending, CancellationTokenSource abandon)
    {
        try
        {
            await pending.WaitAsync(ReaderGrace);
        }
        catch (TimeoutException)
        {
            await abandon.CancelAsync();
            _ = pending.ContinueWith(
                static (t, state) =>
                {
                    _ = t.Exception;
                    ((CancellationTokenSource)state!).Dispose();
                },
                abandon,
                TaskContinuationOptions.ExecuteSynchronously);

            return false;
        }
        catch (Exception)
        {
            // A pipe can close during shutdown. Preserve whatever output the readers captured.
        }

        abandon.Dispose();
        return pending.IsCompletedSuccessfully;
    }

    private sealed class Run(Process process, Action? onOutputActivity)
    {
        public ExceptionDispatchInfo? CallbackFailure { get; private set; }

        public async Task PumpAsync(
            StreamReader reader,
            Capture capture,
            Func<string, ValueTask>? onLine,
            bool killWhenCapped,
            CancellationToken abandon)
        {
            try
            {
                await ReadAsync(reader, capture, onLine, killWhenCapped, abandon);
            }
            catch (OperationCanceledException) when (abandon.IsCancellationRequested)
            {
                // Expiry of the drain grace period must not discard output already captured.
            }
        }

        private async Task ReadAsync(
            StreamReader reader,
            Capture capture,
            Func<string, ValueTask>? onLine,
            bool killWhenCapped,
            CancellationToken abandon)
        {
            if (onLine is null)
            {
                var buffer = new char[4096];
                int read;
                while ((read = await reader.ReadAsync(buffer.AsMemory(), abandon)) > 0)
                {
                    Keep(capture, buffer.AsSpan(0, read), isLine: false, killWhenCapped);
                }

                return;
            }

            while (await reader.ReadLineAsync(abandon) is { } line)
            {
                Keep(capture, line, isLine: true, killWhenCapped);

                if (CallbackFailure is not null)
                {
                    continue;
                }

                try
                {
                    await onLine(line);
                }
                catch (Exception ex)
                {
                    // Never leave the process running unattended; the failure is rethrown once it is gone.
                    CallbackFailure = ExceptionDispatchInfo.Capture(ex);
                    KillTree(process);
                }
            }
        }

        private void Keep(Capture capture, ReadOnlySpan<char> text, bool isLine, bool killWhenCapped)
        {
            onOutputActivity?.Invoke();
            if (capture.Append(text, isLine) && killWhenCapped)
            {
                KillTree(process);
            }
        }
    }

    private sealed class Capture(int max, int tail)
    {
        private readonly Lock _lock = new();
        private readonly StringBuilder _text = new();

        public bool Capped { get; private set; }

        public bool Append(ReadOnlySpan<char> text, bool isLine)
        {
            lock (_lock)
            {
                var wasCapped = Capped;
                var length = text.Length + (isLine ? 1 : 0);
                var room = Math.Max(max - _text.Length, 0);
                if (length <= room || tail > 0)
                {
                    _text.Append(text);
                    if (isLine)
                    {
                        _text.Append('\n');
                    }
                    if (_text.Length > max)
                    {
                        _text.Remove(max - tail, _text.Length - max);
                        Capped = true;
                    }
                }
                else
                {
                    _text.Append(text[..Math.Min(room, text.Length)]);
                    Capped = true;
                }

                return Capped && !wasCapped;
            }
        }

        public string Text()
        {
            lock (_lock)
            {
                return _text.ToString();
            }
        }
    }
}
