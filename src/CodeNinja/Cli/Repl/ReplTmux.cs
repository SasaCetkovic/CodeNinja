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
///     prompt, replaced at each session switch and closed only at disposal.
/// </summary>
public partial class Repl
{
    // The sub-agent panes; null unless tmux.enabled was on and every check passed at startup.
    private readonly TmuxPanes? _tmuxPanes;

    /// <summary>
    ///     The panes, decided once at startup: none while <c>tmux.enabled</c> is not <c>true</c>; with it on, none, and one
    ///     <c>startup-note</c> naming the check that failed, unless CodeNinja runs inside tmux (<c>TMUX</c>), a <c>tmux</c>
    ///     executable resolves (on <c>PATH</c> with <c>PATHEXT</c>, so psmux's <c>tmux.exe</c> is found, unless
    ///     <see cref="ReplOptions.ResolveExecutable" /> is set) and this process's own path is known.
    /// </summary>
    private TmuxPanes? CreateTmuxPanes(ReplOptions options)
    {
        if (_settings.Tmux?.Enabled != true)
        {
            return null;
        }

        var check = TmuxPanes.Check(
            options.TmuxEnvironment ?? Environment.GetEnvironmentVariable,
            options.ResolveExecutable ?? (name => ExecutableSearch.FindOnPath(name, tryPathExtensions: true)),
            Environment.ProcessPath,
            Environment.GetCommandLineArgs().FirstOrDefault(),
            options.TmuxRunner);

        if (check.Note is { } note)
        {
            _logger.StartupNote(note);
        }

        return check.Panes;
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
    ///     Closes every pane while the REPL is disposed, the chat pane included, best effort: the session-lifetime token is
    ///     canceled by then, so the close runs under one of its own, bounded by the tmux commands' own timeouts.
    /// </summary>
    private async Task CloseTmuxPanesAtDisposeAsync()
    {
        if (_tmuxPanes is null)
        {
            return;
        }

        using var closing = new CancellationTokenSource();
        await CloseTmuxPanesAsync(closing.Token);
        LogTmuxFailures(await _tmuxPanes.CloseChatAsync(closing.Token));
    }

    private void LogTmuxFailures(IReadOnlyList<TmuxFailure> failures)
    {
        foreach (var failure in failures)
        {
            _logger.TmuxCommandFailed(failure.Command, DisplayText.OneLine(failure.Error));
        }
    }
}
