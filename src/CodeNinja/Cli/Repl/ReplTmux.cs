using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    // Only the two-line status pane is tmux-specific. Herdr takes precedence for other panes.
    private readonly TmuxPanes? _tmuxPanes;
    private readonly TmuxPanes? _statusTmux;
    private ITmuxRunner? _herdrPaneRunner;
    private HerdrPanes? _herdrPanes;
    private HerdrCoreViewers? _herdrCoreViewers;
    private ViewerPanes? Viewers => (ViewerPanes?)_herdrPanes ?? _tmuxPanes;
    private ChildViewerPanes? ChildViewers => (ChildViewerPanes?)Viewers ?? _herdrCoreViewers;

    private (TmuxPanes? Panes, TmuxPanes? Status) CreateTmuxPanes(ReplOptions options)
    {
        _herdrPaneRunner = options.HerdrPaneRunner;
        var agentPanes = _settings.Tmux?.Enabled == true;
        var statusPane = _settings.Tmux?.StatusPane == true;
        if (!agentPanes && !statusPane)
        {
            return (null, null);
        }

        var check = TmuxPanes.Check(
            options.TmuxEnvironment ?? Environment.GetEnvironmentVariable,
            // Use PATHEXT to find psmux's tmux.exe on Windows.
            options.ResolveExecutable ?? (name => ExecutableSearch.FindOnPath(name, tryPathExtensions: true)),
            Environment.ProcessPath,
            Environment.GetCommandLineArgs().FirstOrDefault(),
            options.TmuxRunner,
            agentPanes,
            statusPane);

        if (check.Note is { } note)
        {
            _logger.StartupNote(note);
        }

        return (agentPanes ? check.Panes : null, statusPane ? check.Panes : null);
    }

    // Only the interactive REPL calls this, never ACP or one-shot runs.
    private void StartHerdrPanes()
    {
        if (_settings.Restricted || _settings.Herdr is not { Enabled: not false, Panes: true }) return;
        if (_herdr is not null)
        {
            var environment = _herdrEnvironment ?? Environment.GetEnvironmentVariable;
            var shell = Path.GetFileNameWithoutExtension(environment("SHELL"));
            if (OperatingSystem.IsWindows() || shell is "nu" or "pwsh" or "powershell" or "csh" or "tcsh")
            {
                _logger.StartupNote("herdr.panes needs a Bourne-compatible pane shell such as sh, bash or zsh on macOS or Linux; native panes are off");
            }
            else
            {
                _herdrPanes = HerdrPanes.Create(environment, _herdrPaneRunner);
            }
        }

        // Interactive Core runners use an explicit /bin/sh, independently of the user's login shell.
        if (_herdrPanes is null && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && HerdrCoreTerminalId is { } parent &&
            (_settings.Agents?.Claude?.EffectiveInteractive == true || _settings.Agents?.Agy?.EffectiveInteractive == true) &&
            Environment.ProcessPath is { } process && HerdrCorePanes.ResolveHc(_projectRoot, _resolveExecutable) is { } hc)
        {
            _herdrCorePanes = new HerdrCorePanes(hc, parent, TmuxPanes.ViewerCommand(process, Environment.GetCommandLineArgs().FirstOrDefault()));
        }
    }

    // Called only after publishing the App chat bridge. Existing multiplexer viewers win.
    private void StartHerdrCoreViewers(string hc, string terminal)
    {
        if (ChildViewers is null && Environment.ProcessPath is { } process)
        {
            _herdrCoreViewers = new HerdrCoreViewers(hc, terminal, TmuxPanes.ViewerCommand(process, Environment.GetCommandLineArgs().FirstOrDefault()));
        }
    }

    private async Task<TmuxPane?> OpenChildPaneAsync(ChildScope scope, string description, string startLine, string task, CancellationToken cancellationToken)
    {
        if (ChildViewers is not { } viewers)
        {
            return null;
        }

        var id = scope.Child.SessionId;
        var request = new TmuxPaneRequest(
            Path.Combine(_sessionFolder, id + ".pane"),
            viewers is HerdrCoreViewers ? scope.Spawn.Agent : $"Agent {ChildLabel(id)}: {DisplayText.Safe(description)}",
            _terminal.ReasoningVisible,
            _projectRoot,
            viewers is HerdrCoreViewers ? HerdrAgentGroup(scope) : null);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var opening = await viewers.OpenAsync(request, linked.Token);
        LogViewerFailures(opening.Failures);
        opening.Pane?.WriteHeader(startLine, task);

        return opening.Pane;
    }

    private void ShowCallsInPane(ToolInvoker invoker, ChildScope scope)
    {
        if (ChildViewers is null)
        {
            return;
        }

        invoker.CallStarted += call => scope.Pane?.Renderer.Started(call);
        invoker.CallCompleted += call => scope.Pane?.Renderer.Completed(call);
    }

    private async Task CloseTmuxPanesAsync(CancellationToken cancellationToken)
    {
        if (ChildViewers is { } viewers)
        {
            LogViewerFailures(await viewers.CloseAllAsync(cancellationToken));
        }
    }

    private async Task CloseTmuxPanesAtDisposeAsync()
    {
        // The lifetime token is already canceled. Multiplexer commands have their own timeouts.
        using var closing = new CancellationTokenSource();
        await CloseTmuxPanesAsync(closing.Token);
        if (Viewers is not null)
        {
            LogViewerFailures(await Viewers.CloseChatAsync(closing.Token));
        }

        await CloseStatusPaneAsync(closing.Token);
    }

    private void LogViewerFailures(IReadOnlyList<TmuxFailure> failures) => LogPaneFailures(failures, ChildViewers is HerdrPanes or HerdrCoreViewers);

    private void LogInteractiveFailures(IReadOnlyList<TmuxFailure> failures) => LogPaneFailures(failures, InteractivePanes is HerdrPanes or HerdrCorePanes);

    private void LogPaneFailures(IReadOnlyList<TmuxFailure> failures, bool herdr)
    {
        if (!herdr)
        {
            LogTmuxFailures(failures);
            return;
        }

        foreach (var failure in failures)
        {
            _logger.HerdrReportFailed(failure.Command == "split-window" ? "pane split" : failure.Command, DisplayText.OneLine(failure.Error));
        }
    }

    // A display failure must not fail the child or the session.
    private void LogTmuxFailures(IReadOnlyList<TmuxFailure> failures)
    {
        foreach (var failure in failures)
        {
            _logger.TmuxCommandFailed(failure.Command, DisplayText.OneLine(failure.Error));
        }
    }
}
