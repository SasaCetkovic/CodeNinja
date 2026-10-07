using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
/// Sub-agents run by an external CLI (<c>claude -p</c> or <c>agy -p</c>) for agent types with a <c>runner</c>. The CLI
/// uses its own tools, models and sign-in; CodeNinja keeps the child id and transcript, the status lines, the jsonl
/// events and <c>SubagentStop</c>.
/// </summary>
public partial class Repl
{
    private readonly Func<string, string?> _resolveExecutable;

    private async Task<string> RunExternalChildAsync(AgentTypeDefinition type, AIFunctionArguments arguments,
        string description, string prompt, string? context, string? callEffort, CancellationToken cancellationToken)
    {
        string runner = type.Runner!;
        if (context == "fork") return $"error: the {runner} runner does not support fork context";
        AgentMode typeMode = AgentModes.TryParse(type.Mode, out var parsedMode) ? parsedMode : AgentMode.Edit;
        var mode = (AgentMode)Math.Min((int)_gate.Mode, (int)typeMode);
        bool hasScope = type.WriteScope is not null || arguments.ContainsKey("writeScope");
        // The CLI's own tools bypass the mode gate, so a scope could not be enforced.
        if (hasScope && mode == AgentMode.Edit) return $"error: the {runner} runner does not support writeScope";
        string? executable = _resolveExecutable(runner);
        if (executable is null) return $"error: {runner} is not installed or not on PATH";
        string? model = ToolArgs.GetString(arguments, "model") ?? type.Model;
        if (model is not null && string.IsNullOrWhiteSpace(model)) return "error: Agent model must be nonempty";
        string? effort = callEffort ?? type.Effort;
        cancellationToken.ThrowIfCancellationRequested();

        var parent = _session;
        var parentStore = _store;
        string spawnCallId = FunctionInvokingChatClient.CurrentContext?.CallContent?.CallId
            ?? throw new InvalidOperationException("Agent requires a tool invocation call id");
        using var childStore = AllocateChild(parent.SessionId, runner, _prefixParts, spawnCallId);
        parentStore.AppendChildSpawnedEvent(childStore.SessionId, spawnCallId);
        var child = new Session.Session(_projectRoot, _currentProfile, childStore.SessionId, childStore);
        childStore.AppendModeEvent(mode.ToWire());
        var diagnostics = new DiagnosticsLog(_sessionFolder, child.SessionId);
        diagnostics.Write("agent-runner", new { runner, executable, mode = mode.ToWire(), model, effort });
        var hooks = new HookRunner(_settings, executor: _hookExecutor, diagnostics: diagnostics,
            askBrake: new JevAskBrake(_jevDecisions.WithDiagnostics(diagnostics), _sensitiveFiles));
        var jsonLines = JsonLines;

        int toolCount = 0;
        string outcome = "failed";
        // Identifies this child's count line, which each call rewrites in place on a terminal that can.
        var countLine = new object();
        try
        {
            ChildStatus(child.SessionId, $"started: {DisplayText.Safe(description)} (runner '{runner}')");
            jsonLines?.SubagentStart(child.SessionId, spawnCallId, description, runner);
            void ToolCall()
            {
                lock (countLine) ChildProgress(child.SessionId, countLine, ToolCalls(Interlocked.Increment(ref toolCount)));
            }
            ExternalRunRequest Request(string text, string? resumeId) => new(runner, executable, text,
                FullAutonomy: mode == AgentMode.Edit, WorkingDirectory: _projectRoot, Model: model, Effort: effort,
                SystemPrompt: string.IsNullOrWhiteSpace(type.Body) ? null : type.Body.Trim(), ResumeId: resumeId);

            child.CommitUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, prompt)));
            var result = await ExternalRunner.RunAsync(Request(prompt, null), ToolCall, cancellationToken).ConfigureAwait(false);
            int continuations = 0;
            int maxStopContinuations = _settings.Hooks?.MaxStopContinuations ?? 3;
            while (true)
            {
                if (!result.Succeeded) return "error: child failed: " + OneLineStatus(result.Text);
                child.CommitUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, result.Text)));
                var stopResult = await hooks.RunHooksAsync("SubagentStop", new HookContext(
                    SessionId: parent.SessionId, TranscriptPath: parentStore.FilePath, Cwd: _projectRoot,
                    PermissionMode: mode.ToPermissionMode(), StopHookActive: continuations > 0,
                    AgentId: child.SessionId, AgentTranscriptPath: childStore.FilePath, AgentType: type.Name),
                    cancellationToken).ConfigureAwait(false);
                if (!stopResult.IsBlocked) break;
                if (continuations >= maxStopContinuations || result.SessionId is null)
                {
                    diagnostics.Write("hook", new
                    {
                        @event = "SubagentStop",
                        outcome = result.SessionId is null ? "no_resume_id" : "cap_reached",
                        reason = result.SessionId is null ? $"The {runner} run reported no session to resume" : "Max stop continuations reached",
                        continuations, maxStopContinuations
                    });
                    break;
                }
                continuations++;
                string reason = !string.IsNullOrWhiteSpace(stopResult.Reason) ? stopResult.Reason : "SubagentStop hook continuation";
                // The CLI does not read CodeNinja's context blocks, so hook context is plain text after the reason.
                if (!string.IsNullOrWhiteSpace(stopResult.AdditionalContext))
                    reason += "\n\nAdditional context from a hook:\n" + stopResult.AdditionalContext.Trim();
                child.CommitUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, reason)));
                result = await ExternalRunner.RunAsync(Request(reason, result.SessionId), ToolCall, cancellationToken)
                    .ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            outcome = "completed";
            return result.Text;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            ChildStatus(child.SessionId, $"{outcome} ({ToolCalls(Volatile.Read(ref toolCount))})", countLine);
            jsonLines?.SubagentFinish(child.SessionId, outcome, Volatile.Read(ref toolCount));
        }
    }
}
