using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;

namespace CodeNinja.Config;

/// <summary>
///     How <see cref="ProcessRunner.RunAsync" /> runs one process.
/// </summary>
/// <param name="Timeout">How long the process may run before its tree is killed; null runs it until it exits.</param>
/// <param name="MaxCapturedChars">
///     How many characters each captured stream keeps (the merged stream keeps this many in all); further output is still
///     read, so the process never blocks on a full pipe, but discarded.
/// </param>
/// <param name="MergeOutput">
///     Stdout and stderr are captured together, in arrival order, into <see cref="ProcessRunResult.StandardOutput" />.
/// </param>
/// <param name="StandardInput">Bytes written to stdin before it is closed; null closes stdin at once.</param>
/// <param name="OnStdoutLine">Called for each stdout line (without its line break) as it arrives.</param>
/// <param name="OnStderrLine">Called for each stderr line (without its line break) as it arrives.</param>
/// <param name="KillWhenCapped">
///     The process tree is killed as soon as the stdout capture reaches its cap. Stderr reaching its cap never kills
///     the process: its further output is drained and discarded as without this option.
/// </param>
public sealed record ProcessRunOptions(
    TimeSpan? Timeout = null,
    int MaxCapturedChars = ProcessRunner.DefaultMaxCapturedChars,
    bool MergeOutput = false,
    ReadOnlyMemory<byte>? StandardInput = null,
    Func<string, ValueTask>? OnStdoutLine = null,
    Func<string, ValueTask>? OnStderrLine = null,
    bool KillWhenCapped = false);

/// <summary>
///     The outcome of one run. <see cref="ExitCode" /> is null when the run timed out. With
///     <see cref="ProcessRunOptions.MergeOutput" /> the merged text is in <see cref="StandardOutput" />,
///     <see cref="StandardError" /> is empty and both capped flags tell whether the merged text was cut.
/// </summary>
public sealed record ProcessRunResult(
    int? ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    bool StdoutCapped,
    bool StderrCapped);

/// <summary>
///     The one process runner: every stream redirected as UTF-8, output captured up to a cap while the rest is
///     drained, an optional timeout, optional stdin bytes and per-line callbacks, and the whole process tree killed on
///     timeout or cancellation. After the process exits (or is killed) the readers get <see cref="ReaderGrace" /> to finish,
///     since a backgrounded grandchild may hold a pipe open forever; readers and the input writer still running then are
///     abandoned: the run's abandon token, which they read and write with, is canceled, so they stop at their next read or
///     write instead of leaking. Whatever they captured by then is the result.
/// </summary>
public static class ProcessRunner
{
    /// <summary>The default capture limit per stream.</summary>
    public const int DefaultMaxCapturedChars = 1_000_000;

    /// <summary>How long the output readers may run on after the process exits or is killed.</summary>
    public static readonly TimeSpan ReaderGrace = TimeSpan.FromSeconds(1);

    /// <summary>UTF-8 without a byte order mark, the encoding of every redirected stream.</summary>
    public static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>
    ///     Starts <paramref name="startInfo" /> (its redirection and shell-execute settings are overwritten; encodings not
    ///     set become UTF-8) and waits for it as <paramref name="options" /> say.
    /// </summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The process cannot start.</exception>
    /// <exception cref="OperationCanceledException">
    ///     <paramref name="cancellationToken" /> was canceled; the process tree was killed (synchronously, inside
    ///     <see cref="CancellationTokenSource.Cancel()" />) before this is thrown.
    /// </exception>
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

        // Armed before the start, so a timeout CancelAfter rejects never leaves a started child behind. It is linked to the
        // caller's token only after the kill registration below: callbacks run last-registered first, so a cancellation
        // ends the wait before the kill, and the wait reports it as a cancellation, not as an exit.
        using var timer = new CancellationTokenSource();
        if (options.Timeout is { } timeout)
        {
            timer.CancelAfter(timeout);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        // Canceled when DrainAsync gives up on the readers and the input writer, so an abandoned one stops at its next read
        // or write. Disposed only after it is canceled or every reader and the writer finished (see DrainAsync).
        var abandon = new CancellationTokenSource();
        var run = new Run(process);
        var stdout = new Capture(options.MaxCapturedChars);
        var stderr = options.MergeOutput ? stdout : new Capture(options.MaxCapturedChars);
        var pending = Task.WhenAll(
            run.PumpAsync(process.StandardOutput, stdout, options.OnStdoutLine, options.KillWhenCapped, abandon.Token),
            run.PumpAsync(process.StandardError, stderr, options.OnStderrLine, killWhenCapped: false, abandon.Token),
            WriteInputAsync(process, options.StandardInput, abandon.Token));

        // Kill synchronously inside Cancel() so the tree is gone before the caller reports the cancellation.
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
            await DrainAsync(pending, abandon);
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

    /// <summary>Kills <paramref name="process" /> and all its descendants; never throws.</summary>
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

    /// <param name="abandon">Canceled when the run stops waiting for this writer.</param>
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
            // The process may exit (or be killed) before or while its input is written, or the run may have abandoned the
            // write; its output still tells the story.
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

    /// <summary>
    ///     Waits for the readers and the input writer at most <see cref="ReaderGrace" />; whatever still runs is abandoned:
    ///     <paramref name="abandon" /> is canceled, so it stops at its next read or write, and is disposed once it has.
    /// </summary>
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
            // A reader failing (e.g. the stream closed under it) only loses output it could not read.
        }

        abandon.Dispose();
    }

    /// <summary>The state the readers of one run share: the process and the first failure of a line callback.</summary>
    private sealed class Run(Process process)
    {
        public ExceptionDispatchInfo? CallbackFailure { get; private set; }

        /// <param name="abandon">Canceled when the run stops waiting for this reader; it then ends quietly.</param>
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
                // Abandoned after the reader grace, like a pipe closed under it: what was read is kept.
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

        /// <summary>Keeps what fits under the cap; true when this call reached the cap for the first time.</summary>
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
