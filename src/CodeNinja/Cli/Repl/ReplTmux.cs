using CodeNinja.Tools;

namespace CodeNinja.Cli;

/// <summary>
///     Sub-agents in tmux panes (<c>tmux.enabled</c>): with the setting on at startup and CodeNinja inside tmux, each child,
///     a CodeNinja child or an external runner's, gets a pane of its own that shows its live output (<see cref="TmuxPanes" />).
///     Panes are additive: the main terminal, the jsonl events, the transcripts, the results, <c>SubagentStop</c>,
///     cancellation and exit codes stay what they are without them. A failed tmux command never fails the child or the
///     session; it logs one <c>tmux</c> diagnostic in the log scope current at that moment. A finished child's pane stays
///     open until the next pane opens or the REPL gets its next input line; disposing the REPL closes every pane. The
///     interactive REPL also shows the session chat in a pane of its own (<c>ReplChat</c>), opened before the first
///     prompt, replaced at each session switch and closed only at disposal. The status pane (<c>tmux.statusPane</c>,
///     <c>ReplStatus</c>) shares the same <see cref="TmuxPanes" /> and startup check, and needs no <c>tmux.enabled</c>.
/// </summary>
public partial class Repl
{
    // The sub-agent and chat panes; null unless tmux.enabled was on and every check passed at startup.
    private readonly TmuxPanes? _tmuxPanes;

    // The panes the status pane opens in; null unless tmux.statusPane was on and every check passed at startup. The same
    // instance as _tmuxPanes when both keys are on.
    private readonly TmuxPanes? _statusTmux;

    /// <summary>
    ///     The panes, decided once at startup: none while neither <c>tmux.enabled</c> nor <c>tmux.statusPane</c> is
    ///     <c>true</c>; with either on, none, and one <c>startup-note</c> naming the keys that are on and the check that
    ///     failed, unless CodeNinja runs inside tmux (<c>TMUX</c>), a <c>tmux</c> executable resolves (on <c>PATH</c> with
    ///     <c>PATHEXT</c>, so psmux's <c>tmux.exe</c> is found, unless <see cref="ReplOptions.ResolveExecutable" /> is set) and
    ///     this process's own path is known. One <see cref="TmuxPanes" /> serves both: the sub-agent and chat panes get it
    ///     only with <c>tmux.enabled</c>, the status pane only with <c>tmux.statusPane</c>.
    /// </summary>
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

    /// <summary>
    ///     Opens the child's pane and writes its header (<paramref name="startLine" />, then <paramref name="task" />); null
    ///     when panes are off, the split failed, or the call (<paramref name="cancellationToken" />) or the session ended
    ///     first. Its tmux failures are logged in the current log scope, the child's.
    /// </summary>
    private async Task<TmuxPane?> OpenChildPaneAsync(ChildScope scope, string description, string startLine, string task, CancellationToken cancellationToken)
    {
        if (_tmuxPanes is null)
        {
            return null;
        }

        var id = scope.Child.SessionId;
        var request = new TmuxPaneRequest(
            Path.Combine(_sessionFolder, id + ".pane"),
            $"Agent {DisplayText.Safe(id)}: {DisplayText.Safe(description)}",
            _terminal.ReasoningVisible,
            _projectRoot);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var opening = await _tmuxPanes.OpenAsync(request, linked.Token);
        LogTmuxFailures(opening.Failures);
        opening.Pane?.WriteHeader(startLine, task);

        return opening.Pane;
    }

    /// <summary>Reports a CodeNinja child's tool calls to its pane, which it looks up when each call is reported.</summary>
    private void ShowCallsInPane(ToolInvoker invoker, ChildScope scope)
    {
        if (_tmuxPanes is null)
        {
            return;
        }

        invoker.CallStarted += call => scope.Pane?.Renderer.Started(call);
        invoker.CallCompleted += call => scope.Pane?.Renderer.Completed(call);
    }

    /// <summary>Closes every sub-agent pane (never the chat pane), logging its failed tmux commands in the current log scope.</summary>
    private async Task CloseTmuxPanesAsync(CancellationToken cancellationToken)
    {
        if (_tmuxPanes is null)
        {
            return;
        }

        LogTmuxFailures(await _tmuxPanes.CloseAllAsync(cancellationToken));
    }

    /// <summary>
    ///     Closes every pane while the REPL is disposed, the chat and status panes included, best effort: the
    ///     session-lifetime token is canceled by then, so the close runs under one of its own, bounded by the tmux commands'
    ///     own timeouts.
    /// </summary>
    private async Task CloseTmuxPanesAtDisposeAsync()
    {
        using var closing = new CancellationTokenSource();
        if (_tmuxPanes is not null)
        {
            await CloseTmuxPanesAsync(closing.Token);
            LogTmuxFailures(await _tmuxPanes.CloseChatAsync(closing.Token));
        }

        await CloseStatusPaneAsync(closing.Token);
    }

    private void LogTmuxFailures(IReadOnlyList<TmuxFailure> failures)
    {
        foreach (var failure in failures)
        {
            _logger.TmuxCommandFailed(failure.Command, DisplayText.OneLine(failure.Error));
        }
    }
}
