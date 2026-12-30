using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    // Status and external interactive runners require real tmux, even when Herdr owns the viewers.
    private readonly TmuxPanes? _tmuxPanes;
    private readonly TmuxPanes? _statusTmux;
    private ITmuxRunner? _herdrPaneRunner;
    private HerdrPanes? _herdrPanes;
    private ViewerPanes? Viewers => (ViewerPanes?)_herdrPanes ?? _tmuxPanes;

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
        if (!_settings.Restricted && _settings.Herdr is { Enabled: not false, Panes: true } && _herdr is not null)
        {
            var environment = _herdrEnvironment ?? Environment.GetEnvironmentVariable;
            var shell = Path.GetFileNameWithoutExtension(environment("SHELL"));
            if (OperatingSystem.IsWindows() || shell is "nu" or "pwsh" or "powershell" or "csh" or "tcsh")
            {
                _logger.StartupNote("herdr.panes needs a Bourne-compatible pane shell such as sh, bash or zsh on macOS or Linux; native panes are off");
                return;
            }

            _herdrPanes = HerdrPanes.Create(environment, _herdrPaneRunner);
        }
    }

    private async Task<TmuxPane?> OpenChildPaneAsync(ChildScope scope, string description, string startLine, string task, CancellationToken cancellationToken)
    {
        if (Viewers is null)
        {
            return null;
        }

        var id = scope.Child.SessionId;
        var request = new TmuxPaneRequest(
            Path.Combine(_sessionFolder, id + ".pane"),
            $"Agent {ChildLabel(id)}: {DisplayText.Safe(description)}",
            _terminal.ReasoningVisible,
            _projectRoot);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var opening = await Viewers.OpenAsync(request, linked.Token);
        LogViewerFailures(opening.Failures);
        opening.Pane?.WriteHeader(startLine, task);

        return opening.Pane;
    }

    private void ShowCallsInPane(ToolInvoker invoker, ChildScope scope)
    {
        if (Viewers is null)
        {
            return;
        }

        invoker.CallStarted += call => scope.Pane?.Renderer.Started(call);
        invoker.CallCompleted += call => scope.Pane?.Renderer.Completed(call);
    }

    private async Task CloseTmuxPanesAsync(CancellationToken cancellationToken)
    {
        if (Viewers is null)
        {
            return;
        }

        LogViewerFailures(await Viewers.CloseAllAsync(cancellationToken));
    }

    private async Task CloseTmuxPanesAtDisposeAsync()
    {
        // The lifetime token is already canceled. Multiplexer commands have their own timeouts.
        using var closing = new CancellationTokenSource();
        if (Viewers is not null)
        {
            await CloseTmuxPanesAsync(closing.Token);
            LogViewerFailures(await Viewers.CloseChatAsync(closing.Token));
        }

        await CloseStatusPaneAsync(closing.Token);
    }

    private void LogViewerFailures(IReadOnlyList<TmuxFailure> failures)
    {
        if (_herdrPanes is null)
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
