using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     The Herdr reports (<c>herdr.enabled</c>, on by default): when the interactive REPL runs inside a Herdr pane (the
///     <c>HERDR_*</c> variables), it reports its state to that pane as the agent <c>codeninja</c> (<see cref="HerdrReporter" />):
///     <c>idle</c> while its prompt waits, <c>blocked</c> with the offer's question while the plan or handoff offer waits,
///     <c>working</c> otherwise, each with the session to resume once its file exists and <c>codeninja</c> is on PATH; a
///     session switch reports the new session. While a question pane is open, the report is <c>blocked</c> with the
///     question of the latest one opened, whatever the REPL reports meanwhile; once the last closes, the state the REPL last
///     reported itself is reported again. Disposal releases the pane. One-shot runs report nothing. The reports run
///     in the background and never touch the terminal; a session log gets one <c>herdr</c> record for its first failed
///     report.
/// </summary>
public partial class Repl
{
    // What the Herdr check reads for the HERDR_* variables, and the runner it uses; the process's own when null.
    private Func<string, string?>? _herdrEnvironment;
    private IHerdrRunner? _herdrRunner;

    // 1 once the current session log has its herdr record (Interlocked); a session switch resets it.
    private int _herdrFailureLogged;

    // Whether a codeninja executable is on PATH, so a report can name the command that resumes the session; looked up once.
    private bool _herdrCanResume;

    // Guards the state, its question and the open questions, so each report sends the state as it stands.
    private readonly Lock _herdrLock = new();

    // The state the REPL last reported itself and its offer question, for a session switch or the last question pane's
    // close to report again.
    private HerdrState _herdrState = HerdrState.Working;
    private string? _herdrMessage;

    // The open question panes' questions, oldest first; the latest one's is reported while any is open.
    private readonly List<(object Key, string Message)> _herdrQuestions = [];

    // The reporter; null outside Herdr, with herdr.enabled false, and before the interactive REPL runs.
    private HerdrReporter? _herdr;

    // The worktree the session runs in, which the resume command names; null outside one.
    private string? _worktreeName;

    /// <summary>Keeps the Herdr seams and the worktree name of <paramref name="options" /> for <see cref="StartHerdr" />.</summary>
    private void KeepHerdrOptions(ReplOptions options)
    {
        _herdrEnvironment = options.HerdrEnvironment;
        _herdrRunner = options.HerdrRunner;
        _worktreeName = options.WorktreeName;
    }

    /// <summary>
    ///     The interactive REPL starts: unless <c>herdr.enabled</c> is <c>false</c>, the Herdr check runs; inside Herdr
    ///     the REPL reports <c>working</c> from now on, and a check that fails logs its <c>startup-note</c>.
    /// </summary>
    private void StartHerdr()
    {
        if (_settings.Herdr?.Enabled == false || _herdr is not null)
        {
            return;
        }

        var check = HerdrReporter.Check(_herdrEnvironment ?? Environment.GetEnvironmentVariable, _herdrRunner);
        if (check.Note is { } note)
        {
            _logger.StartupNote(note);
        }

        if (check.Reporter is not { } reporter)
        {
            return;
        }

        reporter.Failed += LogHerdrFailure;
        _herdrCanResume = _resolveExecutable("codeninja") is not null;
        _herdr = reporter;
        ReportHerdr(HerdrState.Working);
    }

    /// <summary>
    ///     Reports <paramref name="state" /> (with <paramref name="message" />, an offer's question, for
    ///     <see cref="HerdrState.Blocked" />) and the current session, when the REPL reports to Herdr.
    /// </summary>
    private void ReportHerdr(HerdrState state, string? message = null)
    {
        lock (_herdrLock)
        {
            _herdrState = state;
            _herdrMessage = message;
            ReportHerdrState();
        }
    }

    /// <summary>A question pane opened: Herdr shows <c>blocked</c> with its <paramref name="question" /> (one line).</summary>
    private void OpenHerdrQuestion(object key, string question)
    {
        lock (_herdrLock)
        {
            _herdrQuestions.Add((key, question));
            ReportHerdrState();
        }
    }

    /// <summary>
    ///     The question pane <paramref name="key" /> opened has closed: the latest question still open is reported, or, with
    ///     none, the state the REPL last reported itself.
    /// </summary>
    private void CloseHerdrQuestion(object key)
    {
        lock (_herdrLock)
        {
            if (_herdrQuestions.RemoveAll(q => ReferenceEquals(q.Key, key)) > 0)
            {
                ReportHerdrState();
            }
        }
    }

    /// <summary>After a session switch: the state stands, and the new session is reported with it.</summary>
    private void RestartHerdrSession()
    {
        Interlocked.Exchange(ref _herdrFailureLogged, 0);
        lock (_herdrLock)
        {
            ReportHerdrState();
        }
    }

    /// <summary>
    ///     Reports the state in effect, under <see cref="_herdrLock" />: <c>blocked</c> with the latest open question's text
    ///     while a question pane is open, otherwise the REPL's own state.
    /// </summary>
    private void ReportHerdrState()
    {
        if (_herdr is not { } herdr)
        {
            return;
        }

        var (state, message) = _herdrQuestions.Count > 0 ? (HerdrState.Blocked, _herdrQuestions[^1].Message) : (_herdrState, _herdrMessage);
        herdr.Report(new HerdrReport(state, message, HerdrResumeTarget()), _lifetime.Token);
    }

    /// <summary>
    ///     The session Herdr can resume: its id and <c>codeninja [-w &lt;worktree&gt;] --resume &lt;id&gt;</c>; null while its
    ///     file does not exist yet, or when no <c>codeninja</c> was on PATH as the REPL started.
    /// </summary>
    private HerdrSession? HerdrResumeTarget()
    {
        var id = Session.SessionId;
        if (!_herdrCanResume || !File.Exists(_store.FilePath))
        {
            return null;
        }

        List<string> command = ["codeninja"];
        if (_worktreeName is { } worktree)
        {
            command.AddRange(["-w", worktree]);
        }

        command.AddRange(["--resume", id]);

        return new HerdrSession(id, command);
    }

    /// <summary>The REPL's end: the queued state is dropped and the Herdr pane released, best effort.</summary>
    private async Task ReleaseHerdrAsync()
    {
        if (_herdr is not { } herdr)
        {
            return;
        }

        // The session-lifetime token is canceled by now; the release is bounded by the command's own timeout.
        using var releasing = new CancellationTokenSource();
        await herdr.ReleaseAsync(releasing.Token);
    }

    /// <summary>A failed report: the session log's first one is logged as its one <c>herdr</c> record.</summary>
    private void LogHerdrFailure(string command, string error)
    {
        if (Interlocked.Exchange(ref _herdrFailureLogged, 1) != 0)
        {
            return;
        }

        using var scope = _logger.BeginScope(_logContext);
        _logger.HerdrReportFailed(command, DisplayText.OneLine(error));
    }
}
