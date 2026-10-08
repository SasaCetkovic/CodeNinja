using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     The process run that <c>Bash</c> and <c>PowerShell</c> share: stdin closed, stdout and stderr captured together up to a
///     cap, the call's <c>timeout</c> cut to the tool's cap, and the whole process tree killed on timeout or cancellation.
///     The result is the output followed by <c>exit code: &lt;n&gt;</c>, or <c>error: timed out after &lt;n&gt;s</c> and the
///     partial output.
/// </summary>
internal static class ShellProcess
{
    /// <summary>
    ///     In-memory capture limit; further output is still drained (so the process never blocks) but discarded.
    /// </summary>
    private const int MaxCapturedChars = 1_000_000;

    private const string CappedMarker = "[output capped: further output discarded]";

    /// <summary>
    ///     <see cref="CancellationTokenSource.CancelAfter(TimeSpan)" /> rejects delays above uint.MaxValue - 1 ms.
    /// </summary>
    private const double MaxTimeoutMs = uint.MaxValue - 1.0;

    /// <summary>
    ///     The <c>{command, timeout}</c> schema both shell tools take.
    /// </summary>
    public const string Schema = """
                                 {
                                   "type": "object",
                                   "properties": {
                                     "command": { "type": "string", "description": "The command to execute" },
                                     "timeout": { "type": "number", "exclusiveMinimum": 0, "description": "Optional timeout in milliseconds" }
                                   },
                                   "required": ["command"],
                                   "additionalProperties": false
                                 }
                                 """;

    /// <summary>
    ///     How long to keep reading output after the shell exits; a backgrounded grandchild may hold the pipe open forever.
    /// </summary>
    private static readonly TimeSpan ReaderGrace = TimeSpan.FromSeconds(1);

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>
    ///     The description's timeout sentences for a tool capped at <paramref name="capSeconds" />.
    /// </summary>
    public static string TimeoutDescription(int capSeconds, int defaultCallTimeoutMs)
    {
        return string.Create(CultureInfo.InvariantCulture,
                   $"You can specify an optional timeout in milliseconds (up to {capSeconds * 1000L} ms / {capSeconds / 60.0:0.##} minutes). ") +
               string.Create(CultureInfo.InvariantCulture,
                   $"If not specified, commands time out after {Math.Min(defaultCallTimeoutMs, capSeconds * 1000L)} ms. ") +
               "On timeout the whole process tree is killed and the partial output is returned. ";
    }

    /// <summary>
    ///     A start for <paramref name="fileName" /> in <paramref name="workingDirectory" /> with every stream redirected as UTF-8.
    /// </summary>
    public static ProcessStartInfo StartInfo(string fileName, string workingDirectory)
    {
        return new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };
    }

    /// <summary>
    ///     Runs <paramref name="startInfo" /> for the call's <c>timeout</c> argument (<paramref name="defaultCallTimeoutMs" /> when
    ///     omitted), cut to <paramref name="capSeconds" />.
    /// </summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The process cannot start.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled; the tree is gone.</exception>
    public static async Task<string> RunAsync(ProcessStartInfo startInfo, AIFunctionArguments args, int capSeconds,
        int defaultCallTimeoutMs, CancellationToken cancellationToken)
    {
        var requestedMs = GetDouble(args, "timeout") ?? defaultCallTimeoutMs;
        var effectiveMs = Math.Min(Math.Min(requestedMs, capSeconds * 1000.0), MaxTimeoutMs);

        if (effectiveMs <= 0) return "error: timeout must be greater than 0";

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        process.StandardInput.Close();

        var output = new Capture();
        var readers = Task.WhenAll(
            PumpAsync(process.StandardOutput, output),
            PumpAsync(process.StandardError, output));

        // Kill synchronously inside Cancel() so the tree is gone before the invoker reports "error: cancelled".
        using var cancelRegistration = cancellationToken.Register(() => KillTree(process));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(effectiveMs));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            await DrainAsync(readers).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var partial = Snapshot(output);
            var seconds = (effectiveMs / 1000.0).ToString(CultureInfo.InvariantCulture);

            return partial.Length == 0
                ? $"error: timed out after {seconds}s"
                : $"error: timed out after {seconds}s\n{partial}";
        }

        await DrainAsync(readers).ConfigureAwait(false);

        var text = Snapshot(output);
        var exit = $"exit code: {process.ExitCode.ToString(CultureInfo.InvariantCulture)}";

        if (text.Length == 0) return exit;

        return text.EndsWith('\n') ? text + exit : text + "\n" + exit;
    }

    private static async Task PumpAsync(StreamReader reader, Capture output)
    {
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
            lock (output)
            {
                var room = MaxCapturedChars - output.Text.Length;
                output.Text.Append(buffer, 0, Math.Min(read, Math.Max(room, 0)));
                if (read > room) output.Capped = true;
            }
    }

    /// <summary>
    ///     Waits for the output readers at most <see cref="ReaderGrace" />; readers still running are abandoned.
    /// </summary>
    private static async Task DrainAsync(Task readers)
    {
        try
        {
            await readers.WaitAsync(ReaderGrace).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = readers.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }
        catch (Exception)
        {
            // A reader failing (e.g. the stream closed under it) only loses output it could not read.
        }
    }

    /// <summary>
    ///     The captured text, followed by <see cref="CappedMarker" /> on its own line when output was discarded.
    /// </summary>
    private static string Snapshot(Capture output)
    {
        lock (output)
        {
            var text = output.Text.ToString();

            if (!output.Capped) return text;

            return text.Length == 0 || text.EndsWith('\n') ? text + CappedMarker : text + "\n" + CappedMarker;
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(true);
        }
        catch (Exception)
        {
            // Already exited (or exiting): nothing left to kill.
        }
    }

    private static double? GetDouble(AIFunctionArguments args, string name)
    {
        if (!args.TryGetValue(name, out var value) || value is null) return null;

        return value switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            decimal m => (double)m,
            JsonElement { ValueKind: JsonValueKind.Number } je => je.GetDouble(),
            JsonElement { ValueKind: JsonValueKind.String } js when double.TryParse(js.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) => p,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var ps) => ps,
            _ => null
        };
    }

    private sealed class Capture
    {
        public StringBuilder Text { get; } = new();

        public bool Capped { get; set; }
    }
}