using System.Diagnostics;

namespace CodeNinja.Cli;

internal sealed class VerifyProcess(Action<string>? progress, TimeProvider clock, Func<ProcessStartInfo, ProcessRunOptions, CancellationToken, Task<ProcessRunResult>> run)
{
    private const int _Head = 3072;
    private const int _Tail = 5120;
    private static readonly TimeSpan _heartbeat = TimeSpan.FromSeconds(15);

    internal async Task<ProcessRunResult> RunAsync(ProcessStartInfo start, bool test, CancellationToken cancellationToken, bool separateStreams = false)
    {
        var started = clock.GetUtcNow().Ticks;
        var lastActivity = started;
        using var timer = progress is null ? null : clock.CreateTimer(_ =>
        {
            var now = clock.GetUtcNow().Ticks;
            var elapsed = (now - started) / TimeSpan.TicksPerSecond;
            var silent = (now - Interlocked.Read(ref lastActivity)) / TimeSpan.TicksPerSecond;
            try
            {
                progress($"{(test ? "testing" : "building")} · {elapsed}s elapsed · silent {silent}s");
            }
            catch (Exception)
            {
                // Losing the status display must not abandon the process or release its lease.
            }
        }, null, _heartbeat, _heartbeat);
        var options = new ProcessRunOptions(TimeSpan.FromSeconds(600), (_Head + _Tail) / (separateStreams ? 2 : 1), MergeOutput: !separateStreams)
        {
            ReportCancellation = true,
            TailChars = separateStreams ? _Tail / 2 : _Tail,
            OnOutputActivity = () => Interlocked.Exchange(ref lastActivity, clock.GetUtcNow().Ticks)
        };
        return await run(start, options, cancellationToken);
    }

    // Don't infer a line boundary at the splice between the retained head and tail.
    internal static string LastStdoutLine(ProcessRunResult run)
    {
        var text = run.StandardOutput;
        if (text.EndsWith('\n')) text = text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2] : text[..^1];
        var newline = text.LastIndexOf('\n');
        return run.StdoutCapped && newline < _Head / 2 ? "" : text[(newline + 1)..];
    }

    internal static string Diagnostics(ProcessRunResult run, bool separateStreams = false) => separateStreams
        ? Format(run.StandardOutput, run.StdoutCapped, _Head / 2) + Format(run.StandardError, run.StderrCapped, _Head / 2)
        : Format(run.StandardOutput, run.StdoutCapped, _Head);

    private static string Format(string output, bool capped, int head)
    {
        if (capped && output.Length >= head)
        {
            output = output.Insert(head, "\n… output omitted …\n");
        }
        return output.Length == 0 ? string.Empty : "\n" + string.Join('\n', output.ReplaceLineEndings("\n").Split('\n').Select(DisplayText.Safe)).TrimEnd();
    }

    internal static string Detail(string value) => DisplayText.Safe(value.Length > 1024 ? value[..1024] + "…" : value);
}
