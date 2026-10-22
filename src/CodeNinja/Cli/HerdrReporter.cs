using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace CodeNinja.Cli;

/// <summary>
///     Runs one <c>herdr</c> command for the Herdr reports: an argument list after the executable (<c>pane report-agent …</c>,
///     <c>pane release-agent …</c>), never through a shell.
/// </summary>
public interface IHerdrRunner
{
    /// <summary>
    ///     Runs <c>herdr &lt;arguments&gt;</c>: null when it succeeded, else why it failed (a non-zero exit, a timeout, a
    ///     <c>herdr</c> that cannot start). Only a cancellation of <paramref name="cancellationToken" /> throws.
    /// </summary>
    Task<string?> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}

/// <summary>
///     The <c>herdr</c> executable as an <see cref="IHerdrRunner" />: each command runs as an argument list with stdin
///     closed, under <see cref="Timeout" />, after which its process tree is killed. It inherits CodeNinja's environment,
///     <c>HERDR_SOCKET_PATH</c> included.
/// </summary>
internal sealed class HerdrProcessRunner(string executable) : IHerdrRunner
{
    /// <summary>How long one herdr command may run.</summary>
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

/// <summary>
///     The outcome of the Herdr check (<see cref="HerdrReporter.Check" />): the reporter, or the <c>startup-note</c> text
///     that says which variable is missing; both null outside Herdr.
/// </summary>
internal sealed record HerdrCheck(HerdrReporter? Reporter, string? Note);

/// <summary>
///     The session a report names, so Herdr can resume it after a restart: its id and the command that resumes it
///     (<c>codeninja [-w &lt;worktree&gt;] --resume &lt;id&gt;</c>, starting with the plain command name).
/// </summary>
internal sealed record HerdrSession(string Id, IReadOnlyList<string> ResumeCommand);

/// <summary>
///     One state for Herdr: the state, the question of the offer that blocks (<see cref="HerdrState.Blocked" /> only),
///     and the session to resume, when there is one.
/// </summary>
internal sealed record HerdrReport(HerdrState State, string? Message, HerdrSession? Session);

/// <summary>
///     Reports the interactive REPL's state to the Herdr pane it runs in, as the agent <c>codeninja</c> of the source
///     <c>codeninja</c>: <c>herdr pane report-agent</c> for each new state and <c>herdr pane release-agent</c> at the end.
///     Reports run on the thread pool, one at a time, and only the latest counts: a state reported while another is in
///     flight replaces the one queued, if any. Each command carries <c>--seq</c>, which only rises (the Unix time in
///     milliseconds, or one more than the last). It writes nothing to the terminal and never logs: a failed report raises
///     <see cref="Failed" /> for its owner to log.
/// </summary>
internal sealed class HerdrReporter
{
    /// <summary>The <c>--source</c> and <c>--agent</c> of every command.</summary>
    public const string Name = "codeninja";

    // The startup note's beginning and end, around the variable it names.
    private const string _InsideHerdr = "CodeNinja runs inside Herdr (HERDR_ENV is 1)";
    private const string _ReportsNothing = "so it reports nothing to Herdr";

    private static readonly string[] _Required = ["HERDR_PANE_ID", "HERDR_BIN_PATH", "HERDR_SOCKET_PATH"];

    private readonly Func<long> _clock;
    private readonly Lock _lock = new();
    private readonly string _pane;
    private readonly IHerdrRunner _runner;

    private long _lastSeq;

    // The report waiting for the one in flight; null when none waits.
    private HerdrReport? _queued;

    // Set by ReleaseAsync: nothing more is reported.
    private bool _released;

    // The worker that runs the queued reports; null while none runs.
    private Task? _worker;

    /// <param name="runner">Runs every herdr command.</param>
    /// <param name="pane">The Herdr pane CodeNinja runs in (<c>HERDR_PANE_ID</c>).</param>
    /// <param name="clock">The Unix time in milliseconds; the system clock when null.</param>
    public HerdrReporter(IHerdrRunner runner, string pane, Func<long>? clock = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        ArgumentException.ThrowIfNullOrEmpty(pane);
        _pane = pane;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>A report failed: the subcommand (<c>report-agent</c>) and why. Raised on the worker's thread.</summary>
    public event Action<string, string>? Failed;

    /// <summary>
    ///     Whether CodeNinja runs inside Herdr: nothing outside it (<c>HERDR_ENV</c> is not <c>1</c>); inside it, a reporter
    ///     when <c>HERDR_PANE_ID</c>, <c>HERDR_BIN_PATH</c> (an absolute path) and <c>HERDR_SOCKET_PATH</c> are set and not
    ///     blank, run by <paramref name="runner" /> or else by that executable, otherwise the note naming the first that is
    ///     not.
    /// </summary>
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

    /// <summary>
    ///     Reports <paramref name="report" /> in the background, under <paramref name="cancellationToken" />, which ends a
    ///     report in flight; dropped once <see cref="ReleaseAsync" /> has begun.
    /// </summary>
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

    /// <summary>
    ///     The end: the queued report is dropped, the one in flight ends, then <c>herdr pane release-agent</c> runs under
    ///     <paramref name="cancellationToken" />; its failure is ignored. Nothing is reported afterwards.
    /// </summary>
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
            await _runner.RunAsync(["pane", "release-agent", _pane, "--source", Name, "--agent", Name, "--seq", NextSeq()], cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Herdr keeps the last state it got; nothing else is left to do.
        }
    }

    /// <summary>
    ///     The arguments of <paramref name="report" />: <c>pane report-agent &lt;pane&gt; --source codeninja --agent codeninja
    ///     --state &lt;state&gt; --seq &lt;seq&gt;</c>, then <c>--message &lt;question&gt;</c> for a blocked state, and the session
    ///     to resume, <c>--agent-session-id &lt;id&gt; -- &lt;command&gt;</c>, when there is one.
    /// </summary>
    internal static List<string> ReportArguments(string pane, HerdrReport report, string seq)
    {
        List<string> arguments = ["pane", "report-agent", pane, "--source", Name, "--agent", Name, "--state", StateName(report.State), "--seq", seq];
        if (report.Message is { } message)
        {
            arguments.AddRange(["--message", message]);
        }

        if (report.Session is { } session)
        {
            arguments.AddRange(["--agent-session-id", session.Id, "--"]);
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

    /// <summary>Runs the queued reports, the latest each time, until none is queued.</summary>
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

            string? error;
            try
            {
                error = await _runner.RunAsync(ReportArguments(_pane, report, NextSeq()), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                continue;
            }

            if (error is not null)
            {
                Failed?.Invoke("report-agent", error);
            }
        }
    }

    /// <summary>The next <c>--seq</c>: the Unix time in milliseconds, or one more than the last when that is not later.</summary>
    private string NextSeq()
    {
        lock (_lock)
        {
            _lastSeq = Math.Max(_lastSeq + 1, _clock());

            return _lastSeq.ToString(CultureInfo.InvariantCulture);
        }
    }
}
