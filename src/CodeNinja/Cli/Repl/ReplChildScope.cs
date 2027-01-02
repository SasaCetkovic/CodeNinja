using CodeNinja.CodeIntel;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    // Keep this synchronous so the caller's first event inherits the child's log scope.
    private ChildScope BeginChild(ChildStart start, CancellationToken cancellationToken)
    {
        var spawnCallId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId
                          ?? throw new InvalidOperationException("Agent requires a tool invocation call id");

        var store = AllocateChild(start.Parent.SessionId, start.ProfileOrRunner, start.Parts, spawnCallId, start.ClaudeSessionId, start.Tools ?? Tools);
        SessionLogContext? logContext = null;
        IDisposable? logScope = null;

        try
        {
            start.ParentStore.AppendChildSpawnedEvent(store.SessionId, spawnCallId);
            var child = new Session.Session(_projectRoot, start.Profile, store.SessionId, store, start.RepoMap) { Usage = start.Parent.Usage };
            foreach (var unit in start.History)
            {
                cancellationToken.ThrowIfCancellationRequested();
                child.CommitUnit(unit);
            }

            store.AppendModeEvent(start.Mode.ToWire());
            logContext = SessionLogContext.Bound(_sessionFolder, child.SessionId);
            logScope = _logger.BeginScope(logContext);

            var hooks = _hookRunners.Create(_settings, _askBrake, _hookExecutor);
            var identity = new HookAgentIdentity(
                start.Parent.SessionId,
                start.ParentStore.FilePath,
                child.SessionId,
                store.FilePath,
                start.Call.Type?.Name ?? "");
            var spawn = new AgentSpawn(ChatAgentId(child.SessionId), child.SessionId, spawnCallId, start.Call.Description,
                start.ProfileOrRunner, start.Call.Context ?? "fresh", start.Call.ReviewOf, start.Call.Replaces);

            (ToolInvoker.AgentWait as AgentWait)?.Allocated(spawn);
            return new ChildScope(child, store, _chat.Room.Chat, spawn, logContext, logScope, hooks, identity, start.Mode);
        }
        catch
        {
            logScope?.Dispose();
            logContext?.Dispose();
            store.Dispose();

            throw;
        }
    }

    // Interactive Claude children already have a pane, so they don't need a separate feed pane.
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
            // All runners pass through here once per run, not once per turn or proposed wake.
            if (!scope.Chat.TryRecordAgentStart(scope.Spawn, label.WokenBy, out var error))
            {
                LogChat("lifecycleWriteFailed", scope.Spawn.Agent, label.WokenBy, error);
            }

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
                if (!scope.Chat.TryRecordAgentCompletion(scope.Spawn, scope.Outcome, out var error))
                {
                    LogChat("lifecycleWriteFailed", scope.Spawn.Agent, label.WokenBy, error);
                }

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

    // External runner panes can show a count but not individual tool calls.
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

    private sealed record ChildStart(
        Session.Session Parent,
        SessionStore ParentStore,
        string ProfileOrRunner,
        Profile Profile,
        PrefixParts Parts,
        RepoMapSnapshot? RepoMap,
        IEnumerable<ExchangeUnit> History,
        AgentMode Mode,
        ChildCall Call,
        string? ClaudeSessionId = null,
        IReadOnlyList<AITool>? Tools = null);

    private sealed record ChildRunLabel(string Description, string Task, string Started, string JsonLabel, string? ParentCallId, long? WokenBy = null);

    // A child can wake again after its first run, so the session file may outlive that run's log scope.
    private sealed class ChildScope(
        Session.Session child,
        SessionStore store,
        SessionChat chat,
        AgentSpawn spawn,
        SessionLogContext logContext,
        IDisposable? logScope,
        HookRunner hooks,
        HookAgentIdentity identity,
        AgentMode mode) : IDisposable
    {
        private SessionLogContext? _logContext = logContext;
        private IDisposable? _logScope = logScope;

        public int ToolCount;

        public Session.Session Child { get; } = child;
        public SessionStore Store { get; } = store;
        public SessionChat Chat { get; } = chat;
        public AgentSpawn Spawn { get; } = spawn;
        public string SpawnCallId => Spawn.SpawnCallId;
        public HookRunner Hooks { get; } = hooks;

        public HookAgentIdentity Identity { get; } = identity;
        public AgentMode Mode { get; set; } = mode;
        public Lock CountLock { get; } = new();
        public string Outcome { get; set; } = "failed";
        public TmuxPane? Pane { get; set; }

        public void ResetRun()
        {
            Volatile.Write(ref ToolCount, 0);
            Outcome = "failed";
            Pane = null;
        }

        // Close the scope in the same async flow that called BeginChild.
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
