using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Jev;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     The bookkeeping every child shares, whether it runs as a CodeNinja session or in an external CLI (B4): its file,
///     spawn event, mode event, log and hook runner when it starts, and its status lines and jsonl events while it runs.
/// </summary>
public partial class Repl
{
    /// <summary>
    ///     Allocates the child of <paramref name="parent" /> for the current <c>Agent</c> call: its session file (named after
    ///     <paramref name="profileOrRunner" /> in the header), the parent's <c>childSpawned</c> event, the child session with
    ///     <paramref name="history" /> committed, its <c>mode</c> event, its diagnostics log with one
    ///     <paramref name="diagnosticsKind" /> record, and its hook runner, whose ask brake logs to that log.
    /// </summary>
    private ChildScope BeginChild(
        Session.Session parent,
        SessionStore parentStore,
        string profileOrRunner,
        Profile profile,
        PrefixParts parts,
        RepoMapSnapshot? repoMap,
        IEnumerable<ExchangeUnit> history,
        AgentMode mode,
        string diagnosticsKind,
        object diagnosticsFields,
        CancellationToken cancellationToken)
    {
        var spawnCallId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId
                          ?? throw new InvalidOperationException("Agent requires a tool invocation call id");

        var store = AllocateChild(parent.SessionId, profileOrRunner, parts, spawnCallId);
        DiagnosticsLog? diagnostics = null;

        try
        {
            parentStore.AppendChildSpawnedEvent(store.SessionId, spawnCallId);
            var child = new Session.Session(_projectRoot, profile, store.SessionId, store, repoMap);
            foreach (var unit in history)
            {
                cancellationToken.ThrowIfCancellationRequested();
                child.CommitUnit(unit);
            }

            store.AppendModeEvent(mode.ToWire());
            diagnostics = new DiagnosticsLog(_sessionFolder, child.SessionId);
            diagnostics.Write(diagnosticsKind, diagnosticsFields);

            // DW-81: the child's own Jev decisions (search.rerank, hook.askBrake) log to the child session log.
            var jev = _jevDecisions.WithDiagnostics(diagnostics);
            var hooks = new HookRunner(_settings, _hookExecutor, diagnostics, new JevAskBrake(jev, _sensitiveFiles));

            return new ChildScope(child, store, spawnCallId, diagnostics, jev, hooks);
        }
        catch
        {
            diagnostics?.Dispose();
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
    private async Task<string> RunChildScopeAsync(ChildScope scope, string description, string startedBy, string jsonLabel, Func<Task<string>> body, Action? finish, CancellationToken cancellationToken)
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

    /// <summary>One child from spawn to finish; disposing it closes its log, then its session file.</summary>
    private sealed class ChildScope(
        Session.Session child,
        SessionStore store,
        string spawnCallId,
        DiagnosticsLog diagnostics,
        JevDecisions jev,
        HookRunner hooks) : IDisposable
    {
        /// <summary>The tool calls the child has made so far.</summary>
        public int ToolCount;

        public Session.Session Child { get; } = child;
        public SessionStore Store { get; } = store;
        public string SpawnCallId { get; } = spawnCallId;
        public DiagnosticsLog Diagnostics { get; } = diagnostics;
        public JevDecisions Jev { get; } = jev;
        public HookRunner Hooks { get; } = hooks;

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
                Diagnostics.Dispose();
            }
            finally
            {
                Store.Dispose();
            }
        }
    }
}
