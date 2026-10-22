using CodeNinja.CodeIntel;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     The bookkeeping every child shares, whether it runs as a CodeNinja session or in an external CLI: its file,
///     spawn event, mode event, log and hook runner when it starts, and its status lines and jsonl events while it runs.
/// </summary>
public partial class Repl
{
    /// <summary>
    ///     Allocates the child of <see cref="ChildStart.Parent" /> for the current <c>Agent</c> call: its session file (named
    ///     after <see cref="ChildStart.ProfileOrRunner" /> in the header), the parent's <c>childSpawned</c> event, the child
    ///     session with <see cref="ChildStart.History" /> committed, its <c>mode</c> event, its diagnostics log and its hook
    ///     runner. From here until the scope is disposed, the calling flow logs to the child's log
    ///     (<c>&lt;parentId&gt;.&lt;n&gt;.log.jsonl</c>): BeginChild opens the log scope of the child's own
    ///     <see cref="SessionLogContext" />, which the caller's async method keeps, so the caller logs the child's first
    ///     event (<c>agent-resolution</c> or <c>agent-runner</c>) right after it returns.
    /// </summary>
    private ChildScope BeginChild(ChildStart start, CancellationToken cancellationToken)
    {
        var spawnCallId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId
                          ?? throw new InvalidOperationException("Agent requires a tool invocation call id");

        var store = AllocateChild(start.Parent.SessionId, start.ProfileOrRunner, start.Parts, spawnCallId, start.ClaudeSessionId);
        SessionLogContext? logContext = null;
        IDisposable? logScope = null;

        try
        {
            start.ParentStore.AppendChildSpawnedEvent(store.SessionId, spawnCallId);
            var child = new Session.Session(_projectRoot, start.Profile, store.SessionId, store, start.RepoMap);
            foreach (var unit in start.History)
            {
                cancellationToken.ThrowIfCancellationRequested();
                child.CommitUnit(unit);
            }

            store.AppendModeEvent(start.Mode.ToWire());
            logContext = SessionLogContext.Bound(_sessionFolder, child.SessionId);
            logScope = _logger.BeginScope(logContext);

            // The child's own events (hook, loop, provider, its Jev decisions) are logged in its scope, so they reach its log.
            var hooks = _hookRunners.Create(_settings, _askBrake, _hookExecutor);
            var identity = new HookAgentIdentity(
                start.Parent.SessionId,
                start.ParentStore.FilePath,
                child.SessionId,
                store.FilePath,
                start.AgentType);

            return new ChildScope(child, store, spawnCallId, logContext, logScope, hooks, identity, start.Mode);
        }
        catch
        {
            logScope?.Dispose();
            logContext?.Dispose();
            store.Dispose();

            throw;
        }
    }

    /// <summary>
    ///     Runs one run of a started child (its first run, or a CodeNinja child's wake run): <paramref name="body" /> between
    ///     its status lines, the only ones it writes to stderr: the <see cref="ChildRunLabel.Started" /> line and the jsonl
    ///     <c>subagentStart</c> event (labelled <see cref="ChildRunLabel.JsonLabel" />, with the spawning call's id, or with
    ///     no call and the waking message's id) first, then the finish line with <see cref="ChildScope.Outcome" /> and the
    ///     run's tool call count, and <c>subagentFinish</c>, then <paramref name="finish" />, whatever happens. A cancellation of the run makes the
    ///     outcome <c>canceled</c>. With tmux panes on, the run's pane opens first, with the start line and
    ///     <see cref="ChildRunLabel.Task" /> as its header, and gets the finish line last, which finishes it; an interactive
    ///     claude child (<paramref name="feedPane" /> false) runs in a pane of its own and gets no feed pane.
    /// </summary>
    private async Task<string> RunChildScopeAsync(
        ChildScope scope,
        ChildRunLabel label,
        Func<Task<string>> body,
        Action? finish,
        CancellationToken cancellationToken,
        bool feedPane = true)
    {
        var id = scope.Child.SessionId;
        BeginStatusAgent();
        try
        {
            if (feedPane)
            {
                scope.Pane = await OpenChildPaneAsync(scope, label.Description, $"Agent {ChildLabel(id)}: {label.Started}", label.Task, cancellationToken);
            }

            ChildStatus(id, label.Started);
            JsonLines?.SubagentStart(id, label.ParentCallId, label.Description, label.JsonLabel, label.WokenBy);

            return await body();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            scope.Outcome = "canceled";

            throw;
        }
        finally
        {
            var finished = $"{scope.Outcome} ({ToolCalls(Volatile.Read(ref scope.ToolCount))})";
            try
            {
                ChildStatus(id, finished);
                JsonLines?.SubagentFinish(id, scope.Outcome, Volatile.Read(ref scope.ToolCount));
            }
            finally
            {
                EndStatusAgent();
                scope.Pane?.Finish($"Agent {ChildLabel(id)}: {finished}");
                _logger.ChildFinished(id, scope.Outcome);
                finish?.Invoke();
            }
        }
    }

    /// <summary>
    ///     Counts one of the child's tool calls, for its finish line; with <paramref name="inPane" /> (a runner child, whose
    ///     calls its pane cannot show), the count line in the child's pane is redrawn too. Nothing reaches stderr.
    /// </summary>
    private void CountChildCall(ChildScope scope, bool inPane = false)
    {
        // One child's calls can run concurrently; counting and drawing together keeps the drawn count rising.
        lock (scope.CountLock)
        {
            var calls = Interlocked.Increment(ref scope.ToolCount);
            if (inPane)
            {
                scope.Pane?.WriteCount($"Agent {ChildLabel(scope.Child.SessionId)}: {ToolCalls(calls)}");
            }
        }
    }

    /// <summary>
    ///     The context of a child's <c>SubagentStop</c> hooks: the parent's session and file, the child's, its agent type
    ///     and its mode, given whether a continuation has already run (<c>stop_hook_active</c>).
    /// </summary>
    private HookContext SubagentStopContext(ChildScope scope, bool stopHookActive)
    {
        var identity = scope.Identity;

        return new HookContext(
            identity.SessionId,
            identity.TranscriptPath,
            _projectRoot,
            scope.Mode.ToPermissionMode(),
            StopHookActive: stopHookActive,
            AgentId: identity.AgentId,
            AgentTranscriptPath: identity.AgentTranscriptPath,
            AgentType: identity.AgentType);
    }

    /// <summary>
    ///     What <see cref="BeginChild" /> starts a child with: the parent session and its store, the profile or runner its
    ///     header names, the profile and prefix parts it runs with, its map, the history it starts from, its mode, the agent
    ///     type its hooks see, and, for an interactive claude child, the Claude Code session its header records.
    /// </summary>
    private sealed record ChildStart(
        Session.Session Parent,
        SessionStore ParentStore,
        string ProfileOrRunner,
        Profile Profile,
        PrefixParts Parts,
        RepoMapSnapshot? RepoMap,
        IEnumerable<ExchangeUnit> History,
        AgentMode Mode,
        string AgentType,
        string? ClaudeSessionId = null);

    /// <summary>
    ///     How one run of a child is announced: the <c>Agent</c> call's description, the text its pane's header shows, the
    ///     text after <c>Agent &lt;n&gt;: </c> in its start line, the profile or runner its <c>subagentStart</c> event names,
    ///     and either the spawning call's id (its first run) or the id of the chat message that woke it (a wake run).
    /// </summary>
    private sealed record ChildRunLabel(string Description, string Task, string Started, string JsonLabel, string? ParentCallId, long? WokenBy = null);

    /// <summary>
    ///     One child from spawn to the end of its life, and its current run. Its first run's log scope (from
    ///     <see cref="BeginChild" />) is closed with <see cref="CloseLog" /> in the flow that began it; disposing it closes that
    ///     log if still open, then its session file. An external runner's child is disposed when its run ends, a CodeNinja
    ///     child when its session ends.
    /// </summary>
    private sealed class ChildScope(
        Session.Session child,
        SessionStore store,
        string spawnCallId,
        SessionLogContext logContext,
        IDisposable? logScope,
        HookRunner hooks,
        HookAgentIdentity identity,
        AgentMode mode) : IDisposable
    {
        private SessionLogContext? _logContext = logContext;
        private IDisposable? _logScope = logScope;

        /// <summary>The tool calls the child has made in its current run.</summary>
        public int ToolCount;

        public Session.Session Child { get; } = child;
        public SessionStore Store { get; } = store;
        public string SpawnCallId { get; } = spawnCallId;
        public HookRunner Hooks { get; } = hooks;

        /// <summary>The parent's and the child's session and file, and the agent type, as the child's hooks see them.</summary>
        public HookAgentIdentity Identity { get; } = identity;

        /// <summary>The mode the child runs in: set at spawn, and again by a wake run when the parent's mode changed it.</summary>
        public AgentMode Mode { get; set; } = mode;

        /// <summary>Orders the count updates, so the count a runner's pane draws only rises.</summary>
        public Lock CountLock { get; } = new();

        /// <summary>How the run ended, for its finish line: <c>failed</c> until it completes or is canceled.</summary>
        public string Outcome { get; set; } = "failed";

        /// <summary>The run's tmux pane, set when it starts; null when panes are off or its pane did not open.</summary>
        public TmuxPane? Pane { get; set; }

        /// <summary>Starts another run (a wake run): no calls counted, no outcome and no pane yet.</summary>
        public void ResetRun()
        {
            Volatile.Write(ref ToolCount, 0);
            Outcome = "failed";
            Pane = null;
        }

        /// <summary>Ends the first run's log scope and closes its log; called in the flow that began it, once.</summary>
        public void CloseLog()
        {
            try
            {
                _logScope?.Dispose();
                _logContext?.Dispose();
            }
            finally
            {
                _logScope = null;
                _logContext = null;
            }
        }

        public void Dispose()
        {
            try
            {
                CloseLog();
            }
            finally
            {
                Store.Dispose();
            }
        }
    }
}
