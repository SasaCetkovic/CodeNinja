using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.CodeIntel;
using CodeNinja.Hooks;
using Json.Schema;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tools;

// The result owns these submissions until it commits or returns them to the inbox.
internal sealed record SteerBatch(long Order, string[] Inputs, Action Restore, Action Delivered);

// Only the interactive root installs this observer. Register before any validation or policy decision.
internal interface IAgentWait
{
    AgentInvocation? Register(FunctionInvocationContext context);
    string? Interlock(AIFunction tool);
}

internal abstract class AgentInvocation
{
    public bool Deferred { get; protected set; }
    public Action<string>? Report { get; set; }
    public abstract Task<string> RunAsync(AIFunction function, AIFunctionArguments arguments);
}

/// <summary>
///     A failed or blocked call must return a result to the model without throwing into FICC or terminating the turn.
/// </summary>
public sealed partial class ToolInvoker
{
    // Local transcript metadata: neither the provider's McpCall envelope nor an ordinary
    // tool result with a PostToolUse denial appended can identify these facts on replay.
    internal const string ResolvedMcpAlias = "cn.resolvedMcpAlias";
    internal const string PostToolUseBlocked = "cn.postToolUseBlocked";
    internal const string ResultBodyLength = "cn.resultBodyLength";

    // Record the first boundary, even when chat or steering follows hook context. Tool text
    // itself can contain context markers, so the editor must never guess where it ended.
    private static void MarkResultBody(FunctionCallContent? call, int length)
    {
        if (call is not null)
        {
            (call.AdditionalProperties ??= new AdditionalPropertiesDictionary()).TryAdd(ResultBodyLength, JsonValues.FromNumber(length));
        }
    }

    // A tool's schema never changes, so each function's is built once, for every invoker.
    private static readonly ConditionalWeakTable<AIFunction, JsonSchema> _schemas = new();
    private static readonly AsyncLocal<PolicyScope?> _handlerPolicy = new();
    private static readonly EvaluationOptions _listOutput = new() { OutputFormat = Json.Schema.OutputFormat.List };
    private static readonly SearchValues<char> _invalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());

    private readonly DisplayReadBudget _displayReads;
    private readonly ILogger<ToolInvoker> _logger;
    private readonly RepeatedCallGuard _repeats = new();
    private readonly ConcurrentDictionary<string, SteerBatch> _resultSteers = new(StringComparer.Ordinal);
    private readonly string _sessionFolder;
    private readonly string _sessionId;
    private readonly ToolSettings _settings;
    private readonly ISyntaxChecker _syntaxChecker;

    static ToolInvoker()
    {
        // The library's default enum message names no values; an enum failure must tell the model what is allowed.
        ErrorMessages.Enum = "Value should match one of [[values]]";

        // The library's default else message says the else subschema passed; a failing else must say it failed.
        ErrorMessages.Else = "The if condition failed, and so did the else schema";
    }

    public ToolInvoker(
        string sessionFolder,
        string sessionId,
        ToolSettings settings,
        DisplayReadBudget displayReads,
        ILogger<ToolInvoker> logger,
        ModeGate? gate = null,
        HookRunner? hookRunner = null,
        HookAgentIdentity? agentIdentity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _sessionFolder = sessionFolder;
        _sessionId = sessionId;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        Gate = gate;
        HookRunner = hookRunner;
        Sequencer = new WriteSequencer(TimeSpan.FromSeconds(TimeoutSeconds));
        _syntaxChecker = new SyntaxChecker();
        AgentIdentity = agentIdentity;
        _displayReads = displayReads ?? throw new ArgumentNullException(nameof(displayReads));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private WriteSequencer Sequencer { get; }

    /// <summary>A null gate disables mode and write-scope checks.</summary>
    public ModeGate? Gate { get; }

    public HookRunner? HookRunner { get; }

    private HookAgentIdentity? AgentIdentity { get; }

    private string SpillFolder => Path.Combine(_sessionFolder, _sessionId + ".spill");

    private int TimeoutSeconds => _settings.EffectiveTimeoutSeconds;

    public void SetLoopLimit(int? limit, string? profileName)
    {
        _repeats.SetLimit(limit, profileName);
    }

    /// <summary>Reset between turns so the previous turn's calls don't count toward the new turn's limit.</summary>
    public void ResetRepeats()
    {
        _repeats.Reset();
    }

    /// <summary>
    ///     Append unread chat after truncation so neither the model nor observers miss messages.
    ///     The callback must tolerate concurrent calls.
    /// </summary>
    public Func<string?>? ResultSuffix { get; set; }

    // Only the raw output belongs to the tool. Never include a gate decision, hook instructions,
    // chat or steering in the portion that can be set aside by a request projection.
    internal Action<string, string, string, AIFunctionArguments>? SuccessfulOutput { get; set; }

    internal Func<CancellationToken, (string? Text, SteerBatch? Batch)>? ResultSuffixWithSteers { get; set; }
    internal IAgentWait? AgentWait { get; set; }

    internal string LimitAgentOutput(string output, string callId) => Truncate(output, callId, ToolTruncation.Head);

    // Preparing the transcript can fail and be retried. Only a successful commit consumes a batch.
    internal (string[] Inputs, Action? Commit) PrepareResultSteers(IEnumerable<string> callIds)
    {
        if (_resultSteers.IsEmpty && _pendingReads.IsEmpty)
        {
            return ([], null);
        }

        var reads = new List<KeyValuePair<string, Action>>();
        var batches = new List<KeyValuePair<string, SteerBatch>>();
        foreach (var id in callIds)
        {
            if (_pendingReads.TryGetValue(id, out var publish))
            {
                reads.Add(new(id, publish));
            }

            if (_resultSteers.TryGetValue(id, out var batch))
            {
                batches.Add(new(id, batch));
            }
        }

        // Parallel calls can finish in a different order than the editor submissions they deliver.
        batches.Sort((a, b) => a.Value.Order.CompareTo(b.Value.Order));
        var inputs = batches.SelectMany(pair => pair.Value.Inputs).ToArray();
        return (inputs, () =>
        {
            foreach (var pair in reads)
            {
                if (_pendingReads.TryRemove(pair)) pair.Value();
            }

            foreach (var pair in batches)
            {
                if (_resultSteers.TryRemove(pair))
                {
                    pair.Value.Delivered();
                }
            }
        });
    }

    internal void RestoreUncommittedResultSteers()
    {
        _pendingReads.Clear();
        if (_resultSteers.IsEmpty)
        {
            return;
        }

        foreach (var pair in _resultSteers)
        {
            if (_resultSteers.TryRemove(pair))
            {
                pair.Value.Restore();
            }
        }
    }

    /// <summary>Write calls are sequenced, so plan notifications are serial.</summary>
    public event Action<string>? PlanWritten;

    /// <summary>Handlers can run concurrently and receive the arguments after any hook rewrites.</summary>
    public event Action<ToolCallStarted>? CallStarted;

    // A protocol observer may need the result but not the before/after text used for console diffs.
    internal bool CaptureFileChanges { get; set; } = true;

    /// <summary>Handlers must tolerate concurrent calls and cancellations. File changes are optional.</summary>
    public event Action<ToolCallCompleted>? CallCompleted;

    // A handler can attach its own completion without using provider IDs or arguments as keys.
    internal static bool AfterPolicy(Action<bool> settled)
    {
        ArgumentNullException.ThrowIfNull(settled);
        return _handlerPolicy.Value?.Register(settled) == true;
    }

    public async ValueTask<object?> InvokeAsync(FunctionInvocationContext context, CancellationToken cancellationToken)
    {
        // If a handler invokes another tool, its scope must not be visible to the nested call's hooks.
        _handlerPolicy.Value = null;
        var policy = new PolicyScope { Agent = AgentWait?.Register(context) };
        var debug = _logger.IsEnabled(LogLevel.Debug);
        var started = debug ? Stopwatch.GetTimestamp() : 0;
        var report = CallStarted != null || CallCompleted != null || debug ? new CallReport() : null;
        object? result;
        var finished = false;
        try
        {
            result = await InvokeCoreAsync(context, report, policy, cancellationToken);
            if (context.Function is ToolFunction { InvocationCompleted: { } completed })
            {
                completed(context, result);
            }

            finished = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = "error: canceled";
        }
        catch (TimeoutException)
        {
            result = $"error: timed out after {TimeoutSeconds}s";
        }
        catch (Exception ex)
        {
            result = $"error: {DisplayText.OneLine(ex.Message)}";
        }
        finally
        {
            policy.Settle(finished && policy.Allowed && !cancellationToken.IsCancellationRequested);
        }

        result = AppendSuffix(context, result, cancellationToken);
        if (report != null)
        {
            if (policy.Agent is { Deferred: true } agent)
            {
                agent.Report = answer => Finish(context, report, answer, finished, debug, started);
            }
            else
            {
                Finish(context, report, result, finished, debug, started);
            }
        }

        return result;
    }

    private object? AppendSuffix(FunctionInvocationContext context, object? result, CancellationToken cancellationToken)
    {
        (string? Text, SteerBatch? Batch) suffix;
        try
        {
            suffix = ResultSuffixWithSteers?.Invoke(cancellationToken) ?? (ResultSuffix?.Invoke(), null);
        }
        catch
        {
            // A chat delivery failure must not discard the tool result.
            return result;
        }

        if (suffix.Batch is { } batch && (string.IsNullOrEmpty(suffix.Text) ||
            context.CallContent?.CallId is not { } callId || !_resultSteers.TryAdd(callId, batch)))
        {
            batch.Restore();
            return result;
        }

        if (string.IsNullOrEmpty(suffix.Text))
        {
            return result;
        }

        var text = ResultToString(result);
        MarkResultBody(context.CallContent, text.Length);

        return text.Length == 0 ? suffix.Text : text.EndsWith('\n') ? text + suffix.Text : text + "\n" + suffix.Text;
    }

    private void Finish(FunctionInvocationContext context, CallReport report, object? result, bool finished, bool debug, long started)
    {
        try
        {
            var text = ResultToString(result);
            var outcome = CompletedOutcome(report, text, finished);
            ReportCompleted(context, report, text, outcome);
            if (debug)
            {
                LogFinished(context, outcome, started);
            }
        }
        catch
        {
            // Display and logging never change a call.
        }
    }

    private void LogFinished(FunctionInvocationContext context, ToolCallOutcome outcome, long started)
    {
        var name = outcome switch
        {
            ToolCallOutcome.Succeeded => "succeeded",
            ToolCallOutcome.Failed => "failed",
            ToolCallOutcome.BlockedByGate => "blockedByGate",
            ToolCallOutcome.BlockedByHook => "blockedByHook",
            ToolCallOutcome.StoppedRepeated => "stoppedRepeated",
            _ => "unknown"
        };

        _logger.ToolCallFinished(context.Function.Name, name, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    private static ToolCallOutcome CompletedOutcome(CallReport report, string text, bool finished)
    {
        // When InvocationCompleted throws, its error replaces the result, so a block decided earlier no longer applies.
        if (finished && report.Outcome is { } decided)
        {
            return decided;
        }

        return text.StartsWith("error:", StringComparison.Ordinal) ? ToolCallOutcome.Failed : ToolCallOutcome.Succeeded;
    }

    private void ReportCompleted(FunctionInvocationContext context, CallReport report, string text, ToolCallOutcome outcome)
    {
        var observers = CallCompleted;

        if (observers == null)
        {
            return;
        }

        var reason = outcome is ToolCallOutcome.BlockedByGate or ToolCallOutcome.BlockedByHook
            or ToolCallOutcome.StoppedRepeated
            ? report.Reason
            : null;

        Raise(observers, new ToolCallCompleted(
            context,
            context.Function,
            report.Arguments ?? context.Arguments ?? new AIFunctionArguments(),
            report.Started,
            outcome,
            reason,
            text,
            report.Change));
    }

    private static void Raise<T>(Action<T>? observers, T call)
    {
        if (observers == null)
        {
            return;
        }

        foreach (var observer in observers.GetInvocationList())
        {
            try
            {
                ((Action<T>)observer)(call);
            }
            catch
            {
                // Display never changes a call, and one failing observer does not silence the others.
            }
        }
    }

    private static void MarkBlocked(CallReport? report, ToolCallOutcome outcome, string reason)
    {
        if (report != null)
        {
            report.Outcome = outcome;
            report.Reason = reason;
        }
    }

    private static string GateReason(string blocked)
    {
        const string blockedPrefix = "tool call blocked: ";
        const string errorPrefix = "error: ";

        if (blocked.StartsWith(blockedPrefix, StringComparison.Ordinal))
        {
            return blocked[blockedPrefix.Length..];
        }

        return blocked.StartsWith(errorPrefix, StringComparison.Ordinal) ? blocked[errorPrefix.Length..] : blocked;
    }

    private static string? EditTarget(AIFunction function, AIFunctionArguments arguments)
    {
        if (function is not ToolFunction || function.Name is not (WriteTool.Name or EditTool.Name or DeleteTool.Name) ||
            ToolFunction.GetAccess(function) != ToolAccess.Write)
        {
            return null;
        }

        var filePath = ToolArgs.GetString(arguments, "file_path");

        if (filePath == null || !Path.IsPathFullyQualified(filePath))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(filePath);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget != null;
        }
        catch
        {
            return false;
        }
    }

    // A child's tool hooks must use the same session and agent identity as its SubagentStop hook.
    private HookContext ToolHookContext(PipelineCall call, string? output = null)
    {
        return new HookContext(
            AgentIdentity?.SessionId ?? _sessionId,
            AgentIdentity?.TranscriptPath ?? Path.Combine(_sessionFolder, _sessionId + ".jsonl"),
            Gate?.ProjectRoot ?? Directory.GetCurrentDirectory(),
            Gate?.Mode.ToPermissionMode(),
            call.Function.Name,
            ToolResponse: output,
            AgentId: AgentIdentity?.AgentId,
            AgentTranscriptPath: AgentIdentity?.AgentTranscriptPath,
            AgentType: AgentIdentity?.AgentType)
        {
            DeferredToolInput = call.Input
        };
    }

    private async ValueTask<object?> InvokeCoreAsync(FunctionInvocationContext context, CallReport? report, PolicyScope policy, CancellationToken cancellationToken)
    {
        IDisposable? turn = null;
        try
        {
            // Sequence the original provider call, but resolve before waiting so even a queued
            // cancellation reports the operation. Always release the slot on a malformed envelope.
            var pending = Sequencer.EnterAsync(context, cancellationToken);
            string? error;
            IMutationObserver? observer;
            try
            {
                observer = context.Function is ToolFunction { FileHandler: not null } ? Mutations?.Invoke() : null;
                error = context.Function is ToolFunction { Name: McpTools.CallName, Catalog: { } catalog }
                    ? ResolveMcpCall(context, catalog) : null;
            }
            finally
            {
                turn = await pending;
            }

            var call = new PipelineCall(context, report, policy, cancellationToken);
            return error == null ? await RunPipelineAsync(call, observer) : StopRepeatedCall(call) ?? error;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return "error: canceled";
        }
        catch (WriteSequencer.BudgetTimeoutException ex)
        {
            return $"error: {DisplayText.OneLine(ex.Message)}";
        }
        catch (TimeoutException)
        {
            return $"error: timed out after {TimeoutSeconds}s";
        }
        catch (Exception ex)
        {
            return $"error: {DisplayText.OneLine(ex.Message)}";
        }
        finally
        {
            turn?.Dispose();
        }
    }

    private string? ResolveMcpCall(FunctionInvocationContext context, McpCatalog catalog)
    {
        var envelope = context.Arguments ?? new AIFunctionArguments();
        if (Validate(context.Function, envelope) is { } error)
        {
            return $"error: invalid arguments for {McpTools.CallName}: {error}";
        }

        if (catalog.Resolve(envelope) is not { } target)
        {
            return McpCatalog.Missing;
        }

        // Keep JsonElements intact (notably integers and decimal precision), as for a direct call.
        var input = MeaiJson.ToElement(envelope["arguments"]);
        var arguments = new AIFunctionArguments();
        foreach (var property in input.EnumerateObject())
        {
            arguments.Add(property.Name, property.Value);
        }

        if (context.CallContent is { } call)
        {
            (call.AdditionalProperties ??= new AdditionalPropertiesDictionary())[ResolvedMcpAlias] = JsonValues.FromString(target.Name);
        }
        context.Function = target;
        context.Arguments = arguments;
        return null;
    }

    private async Task<string> RunPipelineAsync(PipelineCall call, IMutationObserver? observer)
    {
        if (StopRepeatedCall(call) is { } stopped)
        {
            return stopped;
        }

        if (AgentWait?.Interlock(call.Function) is { } reason)
        {
            MarkBlocked(call.Report, ToolCallOutcome.BlockedByGate, reason);
            return "error: " + reason;
        }

        if (CheckArguments(call) is { } rejected)
        {
            return rejected;
        }

        if (await RunPreToolUseAsync(call) is { } blocked)
        {
            return blocked;
        }

        if (BeginFileCall(call, observer) is { } conflict)
        {
            return conflict;
        }

        ToolOutput output;
        try
        {
            await ReportStartedAsync(call);
            output = await RunToolAsync(call);
        }
        finally
        {
            FinishMutation(call);
        }

        // Only a call with no applicable post-hook can be deferred. A receipt is not a successful output
        // to archive, and the original worker still owns its completion event.
        if (call.Policy.Agent is { Deferred: true }) return ComposeResult(output, call.PreToolUse, null);

        var (postResult, postCompleted) = await RunPostToolUseAsync(call, output.Text);

        // A post-hook can still reject a plan after the write succeeds.
        ReportPlanWrite(call, output, postResult);

        if (postResult?.IsBlocked == true)
        {
            MarkBlocked(call.Report, ToolCallOutcome.BlockedByHook, BlockReason(postResult));
            if (call.Context.CallContent is { } rejectedCall)
            {
                (rejectedCall.AdditionalProperties ??= new AdditionalPropertiesDictionary())[PostToolUseBlocked] = JsonValues.True;
            }
        }

        var composed = ComposeResult(output, call.PreToolUse, postResult);
        if (output.Succeeded && postResult?.IsBlocked != true && call.Context.CallContent is { } content)
        {
            var body = output.Text;
            if (!ReferenceEquals(body, composed))
            {
                if (!output.Preserved) body = body.TrimEnd('\r', '\n');
                MarkResultBody(content, body.Length);
            }

            SuccessfulOutput?.Invoke(content.CallId, call.Function.Name, body, call.Arguments);
        }

        call.Policy.Allowed = postCompleted && postResult?.IsBlocked != true;
        if (call.Policy.Allowed)
        {
            StageRead(call, output);
        }

        if (call.File?.Warning is not { } warning) return composed;
        MarkResultBody(call.Context.CallContent, composed.Length);
        return composed + "\n" + warning;
    }

    private string? StopRepeatedCall(PipelineCall call)
    {
        if (_repeats.Decide(call.Context) is not { Stopped: true } repeat)
        {
            return null;
        }

        MarkBlocked(call.Report, ToolCallOutcome.StoppedRepeated, $"repeated {repeat.Limit.ToString(CultureInfo.InvariantCulture)} times");

        WriteLoopDiagnostics(call.Function.Name, repeat);

        return RepeatedCallGuard.BlockText(repeat.Limit);
    }

    private string? CheckArguments(PipelineCall call)
    {
        var schemaError = Validate(call.Function, call.Arguments, call.Input);

        if (schemaError != null)
        {
            return $"error: invalid arguments for {call.Function.Name}: {schemaError}";
        }

        var blocked = Gate?.Check(call.Function, call.Arguments);
        if (blocked != null)
        {
            MarkBlocked(call.Report, ToolCallOutcome.BlockedByGate, GateReason(blocked));

            return blocked;
        }

        return null;
    }

    // A hook can change the target path or command, so the original validation and gate decision no longer suffice.
    private async Task<string?> RunPreToolUseAsync(PipelineCall call)
    {
        if (HookRunner == null)
        {
            return null;
        }

        var preContext = ToolHookContext(call);

        var preResult = await HookRunner.RunHooksAsync("PreToolUse", preContext, call.CancellationToken);
        call.PreToolUse = preResult;

        if (preResult.IsBlocked)
        {
            var reason = BlockReason(preResult);
            MarkBlocked(call.Report, ToolCallOutcome.BlockedByHook, reason);

            return $"tool call blocked: {reason}";
        }

        if (preResult.HasInputConflict)
        {
            return "error: conflicting updatedInput from hooks";
        }

        if (!preResult.UpdatedInput.HasValue)
        {
            return null;
        }

        call.ReplaceArguments(ToArguments(preResult.UpdatedInput.Value));

        return CheckArguments(call);
    }

    private async Task ReportStartedAsync(PipelineCall call)
    {
        if (call.Report is not { } report)
        {
            return;
        }

        report.Started = true;
        Raise(CallStarted, new ToolCallStarted(call.Context, call.Function, call.Arguments));

        // Deleting a symbolic link removes the link, not the text a read would follow it to.
        if (CaptureFileChanges && CallCompleted != null && EditTarget(call.Function, call.Arguments) is { } target && !(call.Function.Name == DeleteTool.Name && IsLink(target)))
        {
            var before = await _displayReads.ReadTextAsync(target, missingIsNull: true, call.CancellationToken);

            if (before.Succeeded)
            {
                report.TargetPath = target;
                report.Before = before.Text;
            }
        }
    }

    // Observe the actual, authorized target after any argument rewrite, excluding hook and shell side effects.
    internal Func<string, Action?>? ObserveWrite { get; set; }

    private async Task<ToolOutput> RunToolAsync(PipelineCall call)
    {
        var receipt = ObserveWrite is { } observe && EditTarget(call.Function, call.Arguments) is { } path ? observe(path) : null;
        var output = await InvokeWithTimeoutAsync(call);
        if (call.Policy.Agent is { Deferred: true }) return new ToolOutput(output, true, true);

        var succeeded = !output.StartsWith("error:", StringComparison.Ordinal);
        if (succeeded)
        {
            receipt?.Invoke();
            await ReadChangeAsync(call);
        }

        var syntaxFeedback = succeeded
            ? await CheckSyntaxAsync(call.Function, call.Arguments, call.CancellationToken)
            : string.Empty;

        // Truncate before adding syntax feedback so hooks and the model get every diagnostic.
        var preserve = succeeded && call.Function is ToolFunction { PreserveSuccessfulResult: true };
        var whole = succeeded && call.Function is ToolFunction tool && tool.KeepsWholeOutput(call.Arguments);
        if (!preserve && !whole)
        {
            var truncation = call.Function is ToolFunction fn ? fn.Truncation : ToolTruncation.Head;
            var original = output;
            output = Truncate(output, call.Context.CallContent?.CallId, truncation);
            call.Truncated = !ReferenceEquals(original, output);
        }

        if (syntaxFeedback.Length > 0)
        {
            output = output.TrimEnd('\r', '\n') + "\n" + syntaxFeedback;
        }

        return new ToolOutput(output, succeeded, preserve);
    }

    private async Task ReadChangeAsync(PipelineCall call)
    {
        var report = call.Report;
        if (report?.TargetPath is not { } changed)
        {
            return;
        }

        var deleted = call.Function.Name == DeleteTool.Name;
        var after = await _displayReads.ReadTextAsync(changed, deleted, call.CancellationToken);

        if (after.Succeeded && (after.Text != null || (deleted && report.Before != null)))
        {
            report.Change = new ToolFileChange(changed, report.Before, after.Text ?? string.Empty);
        }
    }

    private async Task<(MergedHookResult? Result, bool Completed)> RunPostToolUseAsync(PipelineCall call, string output)
    {
        if (HookRunner == null)
        {
            return (null, true);
        }

        try
        {
            var postContext = ToolHookContext(call, output);
            var result = await HookRunner.RunHooksAsync("PostToolUse", postContext, call.CancellationToken);
            return (result, !result.Results.Any(hook => hook.IsError || hook.TimedOut));
        }
        catch (OperationCanceledException) when (call.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Preserve the tool output, but do not authorize a secondary publication.
            return (null, false);
        }
    }

    private void ReportPlanWrite(PipelineCall call, ToolOutput output, MergedHookResult? postResult)
    {
        if (Gate != null && postResult?.IsBlocked != true &&
            output.Succeeded &&
            Gate.PlanWritePath(call.Function, call.Arguments) is { } plan)
        {
            PlanWritten?.Invoke(Path.GetFullPath(plan, Gate.ProjectRoot));
        }
    }

    private static string ComposeResult(ToolOutput output, MergedHookResult? preResult, MergedHookResult? postResult)
    {
        var hasAdditions = postResult?.IsBlocked == true ||
                           !string.IsNullOrWhiteSpace(preResult?.AdditionalContext) ||
                           !string.IsNullOrWhiteSpace(postResult?.AdditionalContext);

        if (!hasAdditions)
        {
            return output.Text;
        }

        var parts = new List<string>();
        var trimmed = output.Preserved ? output.Text : output.Text.TrimEnd('\r', '\n');
        if (!string.IsNullOrEmpty(trimmed))
        {
            parts.Add(trimmed);
        }

        if (postResult?.IsBlocked == true)
        {
            parts.Add(BlockReason(postResult));
        }

        if (!string.IsNullOrWhiteSpace(preResult?.AdditionalContext))
        {
            parts.Add(preResult.AdditionalContext);
        }

        if (!string.IsNullOrWhiteSpace(postResult?.AdditionalContext))
        {
            parts.Add(postResult.AdditionalContext);
        }

        var composed = string.Join('\n', parts);

        // A rejected preserved result must not be mistaken for a successful transcript marker.
        return output.Preserved && postResult?.IsBlocked == true ? "tool call blocked: " + composed : composed;
    }

    private static string BlockReason(MergedHookResult result)
    {
        return !string.IsNullOrWhiteSpace(result.Reason) ? result.Reason : "Hook execution blocked";
    }

    private static AIFunctionArguments ToArguments(JsonElement updatedInput)
    {
        var arguments = new AIFunctionArguments();
        foreach (var property in updatedInput.EnumerateObject())
        {
            // Keep the CLR values observers expect, but never round integers or decimals through double.
            var value = property.Value;
            arguments[property.Name] = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => value
            };
        }

        return arguments;
    }

    private void WriteLoopDiagnostics(string tool, RepeatedCallGuard.Decision repeat)
    {
        try
        {
            _logger.LoopStopped(tool, repeat.Count, repeat.Limit, repeat.Profile);
        }
        catch
        {
            // Diagnostics never change a call.
        }
    }

    private async Task<string> CheckSyntaxAsync(AIFunction function, AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (function is not ToolFunction || function.Name is not (WriteTool.Name or EditTool.Name) ||
            ToolFunction.GetAccess(function) != ToolAccess.Write)
        {
            return string.Empty;
        }

        var filePath = ToolArgs.GetString(arguments, "file_path");

        if (filePath == null || !Path.IsPathFullyQualified(filePath))
        {
            return string.Empty;
        }

        try
        {
            if (!_syntaxChecker.SupportsPath(filePath))
            {
                return string.Empty;
            }

            filePath = Path.GetFullPath(filePath);
            var diagnostics = await _syntaxChecker.CheckAsync(filePath, cancellationToken);

            if (diagnostics.Count == 0)
            {
                return string.Empty;
            }

            var lines = new List<string> { "Syntax check (one-based line/column; columns count UTF-16 code units):" };
            foreach (var diagnostic in diagnostics)
            {
                var location = diagnostic.Range.Start;
                lines.Add(FormattableString.Invariant($"{filePath}:{location.Line + 1}:{location.Column + 1}: {diagnostic.Kind} ({diagnostic.NodeType})"));
            }

            return string.Join('\n', lines);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A completed mutation must remain successful even if reading or native parsing fails.
            return $"Syntax-check warning for {filePath}: {DisplayText.OneLine(ex.Message)}";
        }
    }

    private async Task<string> InvokeWithTimeoutAsync(PipelineCall call)
    {
        var previous = _handlerPolicy.Value;
        _handlerPolicy.Value = call.Policy;
        try
        {
            return await InvokeHandlerAsync(call);
        }
        finally
        {
            // WaitAsync can abandon an uncooperative handler. Its async descendants may still
            // hold this scope, but they must not be able to register or retain any callbacks.
            call.Policy.CloseRegistration();
            _handlerPolicy.Value = previous;
        }
    }

    private async Task<string> InvokeHandlerAsync(PipelineCall call)
    {
        var function = call.Function;
        var arguments = call.Arguments;
        var cancellationToken = call.CancellationToken;
        // Managed tools own their cancellation cleanup; wait for it before releasing session resources.
        if (function is ToolFunction { ManagesOwnTimeout: true })
        {
            if (call.Policy.Agent is { } agent) return await agent.RunAsync(function, arguments);
            return ResultToString(await function.InvokeAsync(arguments, cancellationToken));
        }

        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        callCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        var invocation = function is ToolFunction { FileHandler: { } handler }
            ? InvokeNativeAsync(handler, arguments, call.File, callCts.Token)
            : function.InvokeAsync(arguments, callCts.Token).AsTask();
        call.Invocation = invocation;
        try
        {
            // WaitAsync also bounds tools that ignore their token.
            var result = await invocation.WaitAsync(callCts.Token);
            return ResultToString(result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && callCts.IsCancellationRequested)
        {
            ObserveLater(invocation);
            throw new TimeoutException();
        }
        catch (OperationCanceledException)
        {
            ObserveLater(invocation);
            throw;
        }
    }

    private static void ObserveLater(Task task)
    {
        _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    private static string ResultToString(object? result)
    {
        return MeaiJson.ResultToString(result);
    }

    private static string? Validate(AIFunction function, AIFunctionArguments arguments, Lazy<JsonElement>? input = null)
    {
        var schemaElement = function.JsonSchema;

        if (schemaElement.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }

        var schema = _schemas.GetValue(function, static f => JsonSchema.Build(f.JsonSchema));

        // An argument with no JSON form fails the check: as its text it could pass a "string" schema it does not meet.
        JsonElement instance;
        try
        {
            instance = input?.Value ?? MeaiJson.ArgumentsToElement(arguments);
        }
        catch (NotSupportedException)
        {
            return NoJsonForm(arguments);
        }

        var results = schema.Evaluate(instance, _listOutput);

        if (results.IsValid)
        {
            return null;
        }

        return DisplayText.OneLine(FirstError(results) ?? "arguments do not match the schema");
    }

    private static string NoJsonForm(AIFunctionArguments arguments)
    {
        foreach (var (name, value) in arguments)
        {
            try
            {
                _ = MeaiJson.ToElement(value);
            }
            catch (NotSupportedException)
            {
                return $"argument '{name}' has no JSON form ({value?.GetType()})";
            }
        }

        return "arguments have no JSON form";
    }

    private static string? FirstError(EvaluationResults results)
    {
        // Prefer the deepest relevant error: parent keywords such as "properties" give only a generic summary.
        var all = Flatten(results).ToList();
        var entries = all
            .Select(node => new SchemaNode(node, node.EvaluationPath.ToString(), node.InstanceLocation.ToString()))
            .ToList();

        var failed = entries.Where(entry => entry.Node.Errors is { Count: > 0 }).ToList();
        var deciding = failed.Where(entry => Decides(entry.Path, entry.Location, entries)).ToList();
        var best = (deciding.Count > 0 ? deciding : failed)
            .Select(entry => (entry.Node, entry.Location))
            .OrderByDescending(e => e.Location.Count(c => c == '/'))
            .FirstOrDefault();

        if (best.Node == null)
        {
            return null;
        }

        var message = EnumError(best.Node, all) ?? best.Node.Errors!.Values.First();

        return string.IsNullOrEmpty(best.Location) || best.Location == "#" ? message : $"{best.Location}: {message}";
    }

    private static bool Decides(string path, string location, IReadOnlyList<SchemaNode> all)
    {
        // List output includes failures from branches that didn't cause the error. Reporting one under
        // "not" could even suggest the forbidden value. For then/else and contains, prefer the parent's summary.
        foreach (var ancestor in all)
        {
            if (!IsAncestor(ancestor, path, location))
            {
                continue;
            }

            // Node paths end at a schema position, so the first segment after an ancestor's path is a keyword.
            var keyword = path[(ancestor.Path.Length + 1)..].Split('/')[0];

            if (keyword is "not" or "if" or "then" or "else" or "contains")
            {
                return false;
            }

            if (keyword is "anyOf" or "oneOf" && HasValidBranch(ancestor, keyword, all))
            {
                return false;
            }
        }

        return true;
    }

    // Match both path and location because items and contains reuse the same schema path for each item.
    private static bool IsAncestor(SchemaNode ancestor, string path, string location)
    {
        return path.StartsWith(ancestor.Path + "/", StringComparison.Ordinal) &&
               (location == ancestor.Location || location.StartsWith(ancestor.Location + "/", StringComparison.Ordinal));
    }

    private static bool HasValidBranch(SchemaNode ancestor, string keyword, IReadOnlyList<SchemaNode> all)
    {
        return all.Any(sibling => sibling.Node.IsValid && sibling.Location == ancestor.Location &&
                                  ChildEdge(ancestor.Path, sibling.Path) == keyword);
    }

    private static string? EnumError(EvaluationResults node, IReadOnlyList<EvaluationResults> all)
    {
        // An enum error names the allowed values, but those values can mislead if the parent
        // accepted another branch at the same location.
        if (node.Errors != null && node.Errors.TryGetValue("enum", out var own))
        {
            return own;
        }

        var parentPath = node.EvaluationPath.ToString();
        var location = node.InstanceLocation.ToString();
        var children = all
            .Where(child => child.InstanceLocation.ToString() == location)
            .Select(child => (Node: child, Keyword: ChildEdge(parentPath, child.EvaluationPath.ToString())))
            .Where(child => child.Keyword != null)
            .ToList();

        foreach (var (child, keyword) in children)
        {
            if (child.IsValid ||
                (keyword is "anyOf" or "oneOf" && children.Any(sibling => sibling.Keyword == keyword && sibling.Node.IsValid)))
            {
                continue;
            }

            if (EnumError(child, all) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static string? ChildEdge(string parentPath, string childPath)
    {
        // "~1" escaping keeps a "/" inside a property name from looking like a path separator.
        if (childPath.Length <= parentPath.Length + 1 ||
            !childPath.StartsWith(parentPath, StringComparison.Ordinal) ||
            childPath[parentPath.Length] != '/')
        {
            return null;
        }

        var rest = childPath[(parentPath.Length + 1)..].Split('/');

        if (rest is ["$ref"])
        {
            return "$ref";
        }

        return rest is [var keyword, var index] && keyword is "allOf" or "anyOf" or "oneOf" && index.Length > 0 && index.All(char.IsAsciiDigit)
            ? keyword
            : null;
    }

    private static IEnumerable<EvaluationResults> Flatten(EvaluationResults results)
    {
        yield return results;

        if (results.Details == null)
        {
            yield break;
        }

        foreach (var child in results.Details)
        {
            foreach (var nested in Flatten(child))
            {
                yield return nested;
            }
        }
    }

    // Shell errors can appear on the first line, while test summaries and the exit code come last.
    private string Truncate(string output, string? callId, ToolTruncation truncation)
    {
        var max = _settings.EffectiveMaxResultChars;

        if (max <= 0 || output.Length <= max)
        {
            return output;
        }

        string? spillPath = null;
        string? spillError = null;
        try
        {
            Directory.CreateDirectory(SpillFolder);
            spillPath = WriteSpillFile(SafeFileName(callId), output);
        }
        catch (Exception ex)
        {
            spillError = DisplayText.OneLine(ex.Message);
        }

        var total = output.Length.ToString(CultureInfo.InvariantCulture);

        if (truncation == ToolTruncation.HeadAndTail)
        {
            var headLen = max >= 2 ? Math.Max(1, max / 5) : 0;
            if (output.StartsWith("error:", StringComparison.Ordinal))
            {
                var nl = output.IndexOf('\n');
                var errorLineEnd = nl >= 0 ? nl : output.Length;
                var desiredHead = Math.Min(errorLineEnd, max - Math.Max(1, max / 5));
                headLen = Math.Max(headLen, Math.Max(Math.Min(6, max), desiredHead));
            }

            var tailLen = max - headLen;
            if (headLen > 0 && char.IsHighSurrogate(output[headLen - 1]))
            {
                headLen--;
            }

            if (tailLen > 0 && char.IsLowSurrogate(output[^tailLen]))
            {
                tailLen--;
            }

            if (headLen > 0 && tailLen > 0)
            {
                var headShown = headLen.ToString(CultureInfo.InvariantCulture);
                var tailShown = tailLen.ToString(CultureInfo.InvariantCulture);
                var marker = spillPath is not null
                    ? $"[output truncated: showing first {headShown} and last {tailShown} of {total} characters; full output saved to {spillPath}]"
                    : $"[output truncated: showing first {headShown} and last {tailShown} of {total} characters; full output could not be saved: {spillError}]";

                return $"{output[..headLen]}\n{marker}\n{output[^tailLen..]}";
            }

            if (tailLen > 0)
            {
                var tailShown = tailLen.ToString(CultureInfo.InvariantCulture);
                var marker = spillPath is not null
                    ? $"[output truncated: showing last {tailShown} of {total} characters; full output saved to {spillPath}]"
                    : $"[output truncated: showing last {tailShown} of {total} characters; full output could not be saved: {spillError}]";

                return $"{marker}\n{output[^tailLen..]}";
            }
        }

        var kept = output[..(char.IsHighSurrogate(output[max - 1]) ? max - 1 : max)];
        var shown = kept.Length.ToString(CultureInfo.InvariantCulture);

        return spillPath is not null
            ? $"{kept}\n[output truncated: showing {shown} of {total} characters; full output saved to {spillPath}]"
            : $"{kept}\n[output truncated: showing {shown} of {total} characters; full output could not be saved: {spillError}]";
    }

    // Call IDs are unique only per protocol client. An earlier transcript message may still point at the existing file.
    private string WriteSpillFile(string baseName, string output)
    {
        var path = Path.GetFullPath(Path.Combine(SpillFolder, baseName + ".txt"));
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(stream);
            writer.Write(output);

            return path;
        }
        catch (IOException) when (File.Exists(path))
        {
            path = Path.GetFullPath(Path.Combine(SpillFolder, $"{baseName}-{Guid.CreateVersion7():N}.txt"));
            File.WriteAllText(path, output);

            return path;
        }
    }

    private static string SafeFileName(string? callId)
    {
        var name = string.IsNullOrWhiteSpace(callId) ? Guid.CreateVersion7().ToString() : callId;

        if (!name.AsSpan().ContainsAny(_invalidFileNameChars))
        {
            return name;
        }

        return string.Create(name.Length, name, static (chars, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                chars[i] = _invalidFileNameChars.Contains(source[i]) ? '_' : source[i];
            }
        });
    }

    private readonly record struct SchemaNode(EvaluationResults Node, string Path, string Location);

    private sealed class CallReport
    {
        public AIFunctionArguments? Arguments;
        public string? Before;
        public ToolFileChange? Change;
        public ToolCallOutcome? Outcome;
        public string? Reason;
        public bool Started;
        public string? TargetPath;
    }

    private sealed class PolicyScope
    {
        private readonly Lock _gate = new();
        private bool _registrationClosed;
        private Action<bool>? _settled;

        public AgentInvocation? Agent { get; init; }
        public bool Allowed { get; set; }

        public bool Register(Action<bool> settled)
        {
            lock (_gate)
            {
                if (_registrationClosed) return false;
                _settled += settled;
                return true;
            }
        }

        public void CloseRegistration()
        {
            lock (_gate) _registrationClosed = true;
        }

        public void Settle(bool allowed)
        {
            Action<bool>? callbacks;
            lock (_gate)
            {
                _registrationClosed = true;
                callbacks = _settled;
                _settled = null;
            }

            Raise(callbacks, allowed);
        }
    }

    private sealed class PipelineCall
    {
        public PipelineCall(FunctionInvocationContext context, CallReport? report, PolicyScope policy, CancellationToken cancellationToken)
        {
            Context = context;
            Report = report;
            Policy = policy;
            CancellationToken = cancellationToken;
            Function = context.Function;
            Arguments = context.Arguments ?? new AIFunctionArguments();
            Input = Snapshot(Arguments);
            if (report != null)
            {
                report.Arguments = Arguments;
            }
        }

        public FunctionInvocationContext Context { get; }

        public CallReport? Report { get; }

        public PolicyScope Policy { get; }

        public CancellationToken CancellationToken { get; }

        public AIFunction Function { get; }

        public AIFunctionArguments Arguments { get; private set; }

        public Lazy<JsonElement> Input { get; private set; }

        public MergedHookResult? PreToolUse { get; set; }
        public NativeFileCall? File { get; set; }
        public Task? Invocation { get; set; }
        public bool Truncated { get; set; }

        private static Lazy<JsonElement> Snapshot(AIFunctionArguments arguments) => new(() => MeaiJson.ArgumentsToElement(arguments));

        public void ReplaceArguments(AIFunctionArguments arguments)
        {
            Arguments = arguments;
            Input = Snapshot(arguments);
            Context.Arguments = arguments;
            if (Report != null)
            {
                Report.Arguments = arguments;
            }
        }
    }

    private sealed record ToolOutput(string Text, bool Succeeded, bool Preserved);
}
