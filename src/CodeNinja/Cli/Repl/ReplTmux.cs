using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    // The status pane can be enabled independently of the agent and chat panes.
    private readonly TmuxPanes? _tmuxPanes;
    private readonly TmuxPanes? _statusTmux;

    private (TmuxPanes? Panes, TmuxPanes? Status) CreateTmuxPanes(ReplOptions options)
    {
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

    private async Task<TmuxPane?> OpenChildPaneAsync(ChildScope scope, string description, string startLine, string task, CancellationToken cancellationToken)
    {
        if (_tmuxPanes is null)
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
        var opening = await _tmuxPanes.OpenAsync(request, linked.Token);
        LogTmuxFailures(opening.Failures);
        opening.Pane?.WriteHeader(startLine, task);

        return opening.Pane;
    }

    private void ShowCallsInPane(ToolInvoker invoker, ChildScope scope)
    {
        if (_tmuxPanes is null)
        {
            return;
        }

        invoker.CallStarted += call => scope.Pane?.Renderer.Started(call);
        invoker.CallCompleted += call => scope.Pane?.Renderer.Completed(call);
    }

    private async Task CloseTmuxPanesAsync(CancellationToken cancellationToken)
    {
        if (_tmuxPanes is null)
        {
            return;
        }

        LogTmuxFailures(await _tmuxPanes.CloseAllAsync(cancellationToken));
    }

    private async Task CloseTmuxPanesAtDisposeAsync()
    {
        // The lifetime token is already canceled. tmux commands have their own timeouts.
        using var closing = new CancellationTokenSource();
        if (_tmuxPanes is not null)
        {
            await CloseTmuxPanesAsync(closing.Token);
            LogTmuxFailures(await _tmuxPanes.CloseChatAsync(closing.Token));
        }

        await CloseStatusPaneAsync(closing.Token);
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
