using CodeNinja.Session;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    private Func<string, string?>? _herdrEnvironment;
    private IHerdrRunner? _herdrRunner;
    private int _herdrFailureLogged;
    private int _herdrMetadataFailureLogged;
    private bool _herdrCanResume;
    private readonly Lock _herdrLock = new();

    // Keep the REPL's own state so we can restore it when the last question pane closes.
    private HerdrState _herdrState = HerdrState.Working;
    private string? _herdrMessage;
    private readonly List<(object Key, string Message)> _herdrQuestions = [];
    private HerdrReporter? _herdr;
    private HerdrOsc? _herdrOsc;
    private Session.Session? _herdrSession;
    private HerdrSession? _herdrResume;
    private long? _herdrEstimatedContext;
    private string? _worktreeName;

    private void KeepHerdrOptions(ReplOptions options)
    {
        _herdrEnvironment = options.HerdrEnvironment;
        _herdrRunner = options.HerdrRunner;
        _worktreeName = options.WorktreeName;
    }

    private void StartHerdr()
    {
        if (_settings.Restricted || _settings.Herdr?.Enabled == false || _herdr is not null || _herdrOsc is not null)
        {
            return;
        }

        var check = HerdrReporter.Check(_herdrEnvironment ?? Environment.GetEnvironmentVariable, _herdrRunner);
        if (check.Note is { } note)
        {
            _logger.StartupNote(note);
        }

        // For -w, let Core use the process's original cwd, not the worktree that CodeNinja selected.
        var osc = _terminal.IsInteractive && _terminal.OscWriter is not null && HerdrCoreTerminalId is not null
            ? new HerdrOsc(_terminal, _herdrEnvironment, _worktreeName is null ? _projectRoot : null)
            : null;
        if (check.Reporter is { } reporter)
        {
            reporter.Failed += LogHerdrFailure;
        }
        else if (osc is null)
        {
            return;
        }

        _herdrCanResume = (check.Reporter is not null || osc?.CanResume == true) && (_resolveExecutable("codeninja") is not null ||
            OperatingSystem.IsWindows() && _resolveExecutable("codeninja.exe") is not null);
        lock (_herdrLock)
        {
            _herdrSession = Session;
            _herdr = check.Reporter;
            _herdrOsc = osc;
            ReportHerdrState();
        }
    }

    private void ReportHerdr(HerdrState state, string? message = null)
    {
        var session = Session;
        // Refresh the estimate on return to the prompt, never from a provider callback.
        var estimate = state == HerdrState.Idle && (HerdrMetadataEnabled || _herdrPanel is not null) && _promptTokens.Last is null ? EstimateHerdrContext() : null;
        lock (_herdrLock)
        {
            if (_herdrState != state) _herdrPanel?.RequestRefresh();
            _herdrState = state;
            _herdrMessage = message;
            if (state == HerdrState.Idle && ReferenceEquals(session, _herdrSession))
            {
                _herdrEstimatedContext = estimate;
            }

            ReportHerdrState();
        }
    }

    private void OpenHerdrQuestion(object key, string question)
    {
        lock (_herdrLock)
        {
            _herdrQuestions.Add((key, question));
            _herdrPanel?.RequestRefresh();
            ReportHerdrState();
        }
    }

    private void CloseHerdrQuestion(object key)
    {
        lock (_herdrLock)
        {
            if (_herdrQuestions.RemoveAll(q => ReferenceEquals(q.Key, key)) > 0)
            {
                _herdrPanel?.RequestRefresh();
                ReportHerdrState();
            }
        }
    }

    private void RestartHerdrSession()
    {
        Interlocked.Exchange(ref _herdrFailureLogged, 0);
        Interlocked.Exchange(ref _herdrMetadataFailureLogged, 0);
        lock (_herdrLock)
        {
            _herdrQuestions.Clear();
            _herdrSession = Session;
            _herdrEstimatedContext = null;
            _herdrPanel?.RequestRefresh();
            ReportHerdrState();
        }
    }

    private bool HerdrMetadataEnabled => _herdr is not null && _settings.Herdr?.Metadata == true;

    private void RefreshHerdrMetadata(UsageLedger? ledger = null)
    {
        if (ledger is null || ReferenceEquals(ledger, Session.Usage)) _herdrPanel?.RequestRefresh();
        if (!HerdrMetadataEnabled)
        {
            return;
        }

        lock (_herdrLock)
        {
            // An in-flight fork may still deliver usage to the old root ledger after a session change.
            if (ledger is null || ReferenceEquals(ledger, _herdrSession?.Usage))
            {
                ReportHerdrState();
            }
        }
    }

    // Hold _herdrLock through the report so a concurrent question or provider update can't send stale state.
    private void ReportHerdrState()
    {
        // A session switch publishes a new Session before resetting its context and rebinding the integrations.
        if ((_herdr is null && _herdrOsc is null) || _herdrSession is not { } session || !ReferenceEquals(session, Session) || _lifetime.IsCancellationRequested)
        {
            return;
        }

        var (state, message) = _herdrQuestions.Count > 0 ? (HerdrState.Blocked, _herdrQuestions[^1].Message) : (_herdrState, _herdrMessage);
        var metadata = HerdrMetadataEnabled ? SnapshotHerdrMetadata(session, state) : null;
        if (ReferenceEquals(session, Session))
        {
            var target = HerdrResumeTarget(session);
            _herdrOsc?.Report(state, target);
            _herdr?.Report(new HerdrReport(state, message, target, metadata), _lifetime.Token);
        }
    }

    private long? EstimateHerdrContext()
    {
        try
        {
            return CurrentContextFill().Tokens;
        }
        catch (Exception ex)
        {
            // An unavailable estimate shouldn't disrupt either the prompt or the lifecycle report.
            LogHerdrFailure("report-metadata", ex.GetType().Name);
            return null;
        }
    }

    private HerdrMetadata SnapshotHerdrMetadata(Session.Session session, HerdrState state)
    {
        var profile = session.CurrentProfile;
        var reportedTokens = _promptTokens.Last;
        var context = (reportedTokens ?? _herdrEstimatedContext) is long tokens
            ? new ContextFill(tokens, Estimated: reportedTokens is null, profile.ContextWindow)
            : null;
        var activeAgents = Volatile.Read(ref _statusAgents);
        var activity = state switch
        {
            HerdrState.Blocked => "Waiting for input",
            _ when activeAgents == 1 => "Running 1 agent",
            _ when activeAgents > 1 => FormattableString.Invariant($"Running {activeAgents} agents"),
            HerdrState.Idle => "Ready",
            _ => "Working"
        };
        return HerdrMetadata.Create(session.SessionId, CurrentProfileName, profile.Model, session.Usage.Report().Total, context, activity, profile.EffectiveEffort);
    }

    private void ReportHerdrPromptCommitted()
    {
        lock (_herdrLock)
        {
            // The working report can precede the first write. Don't wait for the model to answer.
            if (_herdrResume?.Id is null)
            {
                ReportHerdrState();
            }
        }
    }

    private HerdrSession? HerdrResumeTarget(Session.Session session)
    {
        if (!_herdrCanResume)
        {
            return null;
        }

        var id = File.Exists(session.Store?.FilePath) ? session.SessionId : null;
        // Initially there's no command. After /clear, omitting it would leave Herdr's old --resume in place.
        if (_herdrResume?.Id == id)
        {
            return _herdrResume;
        }

        List<string> command = ["codeninja"];
        if (_worktreeName is { } worktree)
        {
            command.AddRange(["-w", worktree]);
        }

        if (id is not null)
        {
            command.AddRange(["--resume", id]);
        }

        _herdrResume = new HerdrSession(id, command);
        return _herdrResume;
    }

    private async Task ReleaseHerdrAsync()
    {
        lock (_herdrLock)
        {
            _herdrOsc?.Release();
            _herdrOsc = null;
        }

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
        ref var logged = ref (command == "report-metadata" ? ref _herdrMetadataFailureLogged : ref _herdrFailureLogged);
        if (Interlocked.Exchange(ref logged, 1) != 0)
        {
            return;
        }

        using var scope = _logger.BeginScope(_logContext);
        _logger.HerdrReportFailed(command, DisplayText.OneLine(error));
    }
}
