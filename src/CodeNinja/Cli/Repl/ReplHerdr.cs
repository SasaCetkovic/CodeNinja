using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    private Func<string, string?>? _herdrEnvironment;
    private IHerdrRunner? _herdrRunner;
    private int _herdrFailureLogged;
    private bool _herdrCanResume;
    private readonly Lock _herdrLock = new();

    // Keep the REPL's own state so we can restore it when the last question pane closes.
    private HerdrState _herdrState = HerdrState.Working;
    private string? _herdrMessage;
    private readonly List<(object Key, string Message)> _herdrQuestions = [];
    private HerdrReporter? _herdr;
    private string? _worktreeName;

    private void KeepHerdrOptions(ReplOptions options)
    {
        _herdrEnvironment = options.HerdrEnvironment;
        _herdrRunner = options.HerdrRunner;
        _worktreeName = options.WorktreeName;
    }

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

    private void ReportHerdr(HerdrState state, string? message = null)
    {
        lock (_herdrLock)
        {
            _herdrState = state;
            _herdrMessage = message;
            ReportHerdrState();
        }
    }

    private void OpenHerdrQuestion(object key, string question)
    {
        lock (_herdrLock)
        {
            _herdrQuestions.Add((key, question));
            ReportHerdrState();
        }
    }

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

    private void RestartHerdrSession()
    {
        Interlocked.Exchange(ref _herdrFailureLogged, 0);
        lock (_herdrLock)
        {
            ReportHerdrState();
        }
    }

    // Hold _herdrLock through the report so a concurrent pane change can't send stale state.
    private void ReportHerdrState()
    {
        if (_herdr is not { } herdr)
        {
            return;
        }

        var (state, message) = _herdrQuestions.Count > 0 ? (HerdrState.Blocked, _herdrQuestions[^1].Message) : (_herdrState, _herdrMessage);
        herdr.Report(new HerdrReport(state, message, HerdrResumeTarget()), _lifetime.Token);
    }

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
