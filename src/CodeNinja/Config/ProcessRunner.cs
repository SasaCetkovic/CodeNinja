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
    bool KillWhenCapped = false);

public sealed record ProcessRunResult(
    int? ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    bool StdoutCapped,
    bool StderrCapped);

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
        cancellationToken.ThrowIfCancellationRequested();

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
        process.Start();

        // DrainAsync owns disposal because pipe operations can outlive this call.
        var abandon = new CancellationTokenSource();
        var run = new Run(process);
        var stdout = new Capture(options.MaxCapturedChars);
        var stderr = options.MergeOutput ? stdout : new Capture(options.MaxCapturedChars);
        var pending = Task.WhenAll(
            run.PumpAsync(process.StandardOutput, stdout, options.OnStdoutLine, options.KillWhenCapped, abandon.Token),
            run.PumpAsync(process.StandardError, stderr, options.OnStderrLine, killWhenCapped: false, abandon.Token),
            WriteInputAsync(process, options.StandardInput, abandon.Token));

        // Request termination inside Cancel(); Kill itself does not wait for the process to exit.
        // Callbacks run in reverse order: link the wait last so it sees cancellation before the kill looks like an exit.
        using var cancelRegistration = cancellationToken.Register(static state => KillTree((Process)state!), process);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            // A child can close both pipes before exiting. Reap it within the same bounded drain grace.
            await DrainAsync(Task.WhenAll(pending, process.WaitForExitAsync(abandon.Token)), abandon);
            cancellationToken.ThrowIfCancellationRequested();
            timedOut = true;
        }

        if (!timedOut)
        {
            await DrainAsync(pending, abandon);
        }

        run.CallbackFailure?.Throw();

        return new ProcessRunResult(
            timedOut ? null : process.ExitCode,
            stdout.Text(),
            options.MergeOutput ? string.Empty : stderr.Text(),
            timedOut,
            stdout.Capped,
            stderr.Capped);
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(true);
        }
        catch (Exception)
        {
            // Already exited (or exiting), never started, or a descendant could not be killed: nothing more to do.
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

    private static async Task DrainAsync(Task pending, CancellationTokenSource abandon)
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

            return;
        }
        catch (Exception)
        {
            // A pipe can close during shutdown. Preserve whatever output the readers captured.
        }

        abandon.Dispose();
    }

    private sealed class Run(Process process)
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
            if (capture.Append(text, isLine) && killWhenCapped)
            {
                KillTree(process);
            }
        }
    }

    private sealed class Capture(int max)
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
                if (length <= room)
                {
                    _text.Append(text);
                    if (isLine)
                    {
                        _text.Append('\n');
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
