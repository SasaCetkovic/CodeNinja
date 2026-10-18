using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Tools;
using CodeNinja.Utilities;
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

        var store = AllocateChild(start.Parent.SessionId, start.ProfileOrRunner, start.Parts, spawnCallId);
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
    ///     Runs a started child's <paramref name="body" /> between its status lines: the <c>started:</c> line (with
    ///     <paramref name="startedBy" /> in parentheses) and jsonl <c>subagentStart</c> event (labelled
    ///     <paramref name="jsonLabel" />) first, then the finish line with <see cref="ChildScope.Outcome" /> and the tool
    ///     call count, and <c>subagentFinish</c>, then <paramref name="finish" />, whatever happens. A cancellation of the
    ///     call makes the outcome <c>canceled</c>.
    /// </summary>
    private async Task<string> RunChildScopeAsync(
        ChildScope scope,
        string description,
        string startedBy,
        string jsonLabel,
        Func<Task<string>> body,
        Action? finish,
        CancellationToken cancellationToken)
    {
        var id = scope.Child.SessionId;
        try
        {
            ChildStatus(id, $"started: {DisplayText.Safe(description)} ({startedBy})");
            JsonLines?.SubagentStart(id, scope.SpawnCallId, description, jsonLabel);

            return await body();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            scope.Outcome = "canceled";

            throw;
        }
        finally
        {
            try
            {
                ChildStatus(id, $"{scope.Outcome} ({ToolCalls(Volatile.Read(ref scope.ToolCount))})", scope.CountLine);
                JsonLines?.SubagentFinish(id, scope.Outcome, Volatile.Read(ref scope.ToolCount));
            }
            finally
            {
                _logger.ChildFinished(id, scope.Outcome);
                finish?.Invoke();
            }
        }
    }

    /// <summary>Counts one of the child's tool calls and redraws its count line.</summary>
    private void CountChildCall(ChildScope scope)
    {
        // One child's calls can run concurrently; counting and drawing together keeps the drawn count rising.
        lock (scope.CountLock)
        {
            ChildProgress(scope.Child.SessionId, scope.CountLine, ToolCalls(Interlocked.Increment(ref scope.ToolCount)));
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
    ///     type its hooks see.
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
        string AgentType);

    /// <summary>
    ///     One child from spawn to finish; disposing it ends its log scope, closes its log, then its session file. It is
    ///     disposed in the flow that began it.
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
        /// <summary>The tool calls the child has made so far.</summary>
        public int ToolCount;

        public Session.Session Child { get; } = child;
        public SessionStore Store { get; } = store;
        public string SpawnCallId { get; } = spawnCallId;
        public HookRunner Hooks { get; } = hooks;

        /// <summary>The parent's and the child's session and file, and the agent type, as the child's hooks see them.</summary>
        public HookAgentIdentity Identity { get; } = identity;

        /// <summary>The mode the child runs in.</summary>
        public AgentMode Mode { get; } = mode;

        /// <summary>Identifies this child's count line, which each call rewrites in place on a terminal that can.</summary>
        public object CountLine { get; } = new();

        /// <summary>Orders the count updates, so the drawn count only rises.</summary>
        public Lock CountLock { get; } = new();

        /// <summary>How the child ended, for its finish line: <c>failed</c> until it completes or is canceled.</summary>
        public string Outcome { get; set; } = "failed";

        public void Dispose()
        {
            try
            {
                logScope?.Dispose();
                logContext.Dispose();
            }
            finally
            {
                Store.Dispose();
            }
        }
    }
}
