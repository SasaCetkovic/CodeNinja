using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace CodeNinja.Cli;

public interface IHerdrRunner
{
    // A failed report must not fault the worker. Return the error; only cancellation may throw.
    Task<string?> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}

internal sealed class HerdrProcessRunner(string executable) : IHerdrRunner
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private const int _MaxCapturedChars = 4_096;

    public async Task<string?> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var start = new ProcessStartInfo(executable) { CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        ProcessRunResult run;
        try
        {
            run = await ProcessRunner.RunAsync(start, new ProcessRunOptions(Timeout, _MaxCapturedChars), cancellationToken);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return "cannot start herdr: " + DisplayText.OneLine(ex.Message);
        }

        if (run.TimedOut)
        {
            return $"timed out after {Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s";
        }

        return run.ExitCode == 0
            ? null
            : TmuxPanes.FirstLine(run.StandardError) ?? $"exited with code {run.ExitCode?.ToString(CultureInfo.InvariantCulture)}";
    }
}

internal sealed record HerdrCheck(HerdrReporter? Reporter, string? Note);

// A command without an ID starts fresh after /clear, before the next transcript exists.
internal sealed record HerdrSession(string? Id, IReadOnlyList<string> ResumeCommand);

internal sealed record HerdrReport(HerdrState State, string? Message, HerdrSession? Session, HerdrMetadata? Metadata = null);

internal sealed class HerdrReporter
{
    public const string Name = "codeninja";

    private const string _InsideHerdr = "CodeNinja runs inside Herdr (HERDR_ENV is 1)";
    private const string _ReportsNothing = "so it reports nothing to Herdr";

    private static readonly string[] _Required = ["HERDR_PANE_ID", "HERDR_BIN_PATH", "HERDR_SOCKET_PATH"];

    private readonly Func<long> _clock;
    private readonly Lock _lock = new();
    private readonly string _pane;
    private readonly IHerdrRunner _runner;

    private long _lastSeq;

    // Only the latest pane state matters, so a slow command need not queue every transition.
    private HerdrReport? _queued;

    private bool _released;

    private Task? _worker;

    // Owned by the reporter worker; release reads them only after that worker stops.
    private HerdrReport? _sentLifecycle;
    private (HerdrState State, HerdrMetadata Data)? _sentMetadata;
    private string? _metadataSessionId;

    public HerdrReporter(IHerdrRunner runner, string pane, Func<long>? clock = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        ArgumentException.ThrowIfNullOrEmpty(pane);
        _pane = pane;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    // Handlers run on the worker thread.
    public event Action<string, string>? Failed;

    public static HerdrCheck Check(Func<string, string?> environment, IHerdrRunner? runner = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (environment("HERDR_ENV") != "1")
        {
            return new HerdrCheck(null, null);
        }

        if (_Required.FirstOrDefault(name => string.IsNullOrWhiteSpace(environment(name))) is { } missing)
        {
            return new HerdrCheck(null, $"{_InsideHerdr}, but {missing} is not set, {_ReportsNothing}");
        }

        var executable = environment("HERDR_BIN_PATH")!;
        if (!Path.IsPathFullyQualified(executable))
        {
            return new HerdrCheck(null, $"{_InsideHerdr}, but HERDR_BIN_PATH is not an absolute path, {_ReportsNothing}");
        }

        return new HerdrCheck(new HerdrReporter(runner ?? new HerdrProcessRunner(executable), environment("HERDR_PANE_ID")!), null);
    }

    public void Report(HerdrReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        lock (_lock)
        {
            if (_released)
            {
                return;
            }

            _queued = report;
            if (_worker is not null)
            {
                return;
            }

            using (ExecutionContext.SuppressFlow())
            {
                _worker = Task.Run(() => DrainAsync(cancellationToken), cancellationToken);
            }
        }
    }

    // Wait for the worker so no report can arrive after release-agent.
    public async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        Task? worker;
        lock (_lock)
        {
            if (_released)
            {
                return;
            }

            _released = true;
            _queued = null;
            worker = _worker;
        }

        try
        {
            if (worker is not null)
            {
                await worker;
            }
        }
        catch (OperationCanceledException)
        {
            // Canceled before it ran: nothing was in flight.
        }

        try
        {
            if (_metadataSessionId is not null)
            {
                await SendMetadataAsync(null, cancellationToken, logFailure: false);
            }

            await _runner.RunAsync(["pane", "release-agent", _pane, "--source", Name, "--agent", Name, "--seq", NextSeq()], cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Herdr keeps the last state it got; nothing else is left to do.
        }
    }

    internal static List<string> ReportArguments(string pane, HerdrReport report, string seq)
    {
        List<string> arguments = ["pane", "report-agent", pane, "--source", Name, "--agent", Name, "--state", StateName(report.State), "--seq", seq];
        if (report.Message is { } message)
        {
            arguments.AddRange(["--message", message]);
        }

        if (report.Session is { } session)
        {
            if (session.Id is { } id)
            {
                arguments.AddRange(["--agent-session-id", id]);
            }

            arguments.Add("--");
            arguments.AddRange(session.ResumeCommand);
        }

        return arguments;
    }

    private static string StateName(HerdrState state)
    {
        return state switch
        {
            HerdrState.Idle => "idle",
            HerdrState.Blocked => "blocked",
            _ => "working"
        };
    }

    private async Task DrainAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            HerdrReport report;
            lock (_lock)
            {
                if (_queued is not { } queued || cancellationToken.IsCancellationRequested)
                {
                    _queued = null;
                    _worker = null;

                    return;
                }

                report = queued;
                _queued = null;
            }

            try
            {
                await SendReportAsync(report, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Release will clear any metadata that could have made it to the pane.
            }
        }
    }

    private async Task SendReportAsync(HerdrReport report, CancellationToken cancellationToken)
    {
        var lifecycleAccepted = await SendLifecycleAsync(report, cancellationToken);
        if (report.Metadata is not { } metadata || !StillCurrent(cancellationToken))
        {
            return;
        }

        if (_metadataSessionId is { } previous && previous != metadata.SessionId)
        {
            // Clear previous tokens even if the new lifecycle report failed or a replacement update fails.
            await SendMetadataAsync(null, cancellationToken);
        }

        if (lifecycleAccepted && _sentMetadata != (report.State, metadata) && StillCurrent(cancellationToken))
        {
            await SendMetadataAsync(report, cancellationToken);
        }
    }

    private bool StillCurrent(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return !_released && _queued is null && !cancellationToken.IsCancellationRequested;
        }
    }

    private async Task<bool> SendLifecycleAsync(HerdrReport report, CancellationToken cancellationToken)
    {
        if (report.Metadata is { } metadata && _sentLifecycle is { } sent &&
            sent.Metadata?.SessionId == metadata.SessionId && sent.State == report.State && sent.Message == report.Message &&
            SameSession(sent.Session, report.Session))
        {
            return true;
        }

        var error = await _runner.RunAsync(ReportArguments(_pane, report, NextSeq()), cancellationToken);
        if (error is not null)
        {
            _sentLifecycle = null;
            Failed?.Invoke("report-agent", error);

            return false;
        }

        _sentLifecycle = report;

        return true;

        static bool SameSession(HerdrSession? a, HerdrSession? b) => a is null ? b is null
            : b is not null && a.Id == b.Id && a.ResumeCommand.SequenceEqual(b.ResumeCommand);
    }

    private async Task SendMetadataAsync(HerdrReport? report, CancellationToken cancellationToken, bool logFailure = true)
    {
        // A timed-out request may have reached the server, but a failed replacement cannot confirm old tokens were cleared.
        _metadataSessionId ??= report?.Metadata?.SessionId;

        _sentMetadata = null;
        string? error;
        try
        {
            error = await _runner.RunAsync(HerdrMetadata.Arguments(_pane, report, NextSeq()), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
        }

        if (error is null)
        {
            _sentMetadata = report?.Metadata is { } sent ? (report.State, sent) : null;
            _metadataSessionId = report?.Metadata?.SessionId;
        }
        else if (logFailure)
        {
            Failed?.Invoke("report-metadata", error);
        }
    }

    // Herdr sequence numbers must increase even if the clock stalls or moves backward.
    private string NextSeq()
    {
        lock (_lock)
        {
            _lastSeq = Math.Max(_lastSeq + 1, _clock());

            return _lastSeq.ToString(CultureInfo.InvariantCulture);
        }
    }
}
