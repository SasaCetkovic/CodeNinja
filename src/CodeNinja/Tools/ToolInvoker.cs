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

/// <summary>
///     The tool-call choke point, installed as FICC's <c>FunctionInvoker</c>.
///     Order: sequence write/exec calls → stop a call the model already made <c>loopLimit</c> times in a row
///     (<see cref="SetLoopLimit" />), which returns a <c>tool call blocked:</c> notice and writes a <c>loop</c> diagnostics
///     line, skipping validation, the gate, the hooks and the tool (its <see cref="ToolFunction.InvocationCompleted" /> and
///     <see cref="CallCompleted" /> still run, as on every path) → validate arguments against the tool's JSON Schema →
///     mode gate → PreToolUse hooks → re-validate/re-gate if updatedInput → report the call as it runs
///     (<see cref="CallStarted" />) and, with a <see cref="CallCompleted" /> observer, read a Write/Edit target's text within
///     the invoker's <see cref="DisplayReadBudget" />
///     → invoke (with timeout) → read that target again after a non-<c>error:</c> result → check successful Write/Edit syntax →
///     truncate/spill ordinary output → append syntax feedback → PostToolUse hooks →
///     report a successful plan-mode write inside the plan scope (<see cref="PlanWritten" />) only if PostToolUse did not block →
///     append block reason and additionalContext → the tool's <see cref="ToolFunction.InvocationCompleted" /> → report the
///     final result (<see cref="CallCompleted" />), on every path. With a <see cref="ResultSuffix" />, its text (the agent's
///     unread session-chat messages) is appended to every result, on every path, after truncation and before
///     <see cref="CallCompleted" />.
///     Every failure becomes a result string starting with <c>error:</c>, while gate blocks, PreToolUse hook blocks and
///     stopped repeats return <c>tool call blocked:</c>; nothing throws into FICC and
///     <see cref="FunctionInvocationContext.Terminate" /> is never set.
///     The call reports are display-only: an observer's exception is swallowed, and a file read that fails, is over the
///     budget's limits or is not started because too many are still running only drops the
///     <see cref="ToolCallCompleted.Change" />, so observing never changes a call or its result.
/// </summary>
public sealed class ToolInvoker
{
    // A tool's schema never changes, so each function's is built once, for every invoker.
    private static readonly ConditionalWeakTable<AIFunction, JsonSchema> _schemas = new();
    private static readonly EvaluationOptions _listOutput = new() { OutputFormat = Json.Schema.OutputFormat.List };
    private static readonly SearchValues<char> _invalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());

    private readonly DisplayReadBudget _displayReads;
    private readonly ILogger<ToolInvoker> _logger;
    private readonly RepeatedCallGuard _repeats = new();
    private readonly ConcurrentDictionary<string, (long Order, string[] Inputs)> _resultSteers = new(StringComparer.Ordinal);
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

    /// <summary>
    ///     The write sequencer ordering non-read calls; never null.
    /// </summary>
    private WriteSequencer Sequencer { get; }

    /// <summary>
    ///     The mode gate consulted after validation; null means every call is allowed.
    /// </summary>
    public ModeGate? Gate { get; }

    /// <summary>
    ///     The hook runner consulted for PreToolUse and PostToolUse hooks; null means no hooks are run.
    /// </summary>
    public HookRunner? HookRunner { get; }

    /// <summary>
    ///     Sub-agent hook identity used for PreToolUse/PostToolUse; null for a root session, whose tool hooks carry
    ///     its own <c>session_id</c>/<c>transcript_path</c> and no <c>agent_*</c> fields.
    /// </summary>
    private HookAgentIdentity? AgentIdentity { get; }

    /// <summary>
    ///     Folder that receives full outputs of truncated results.
    /// </summary>
    private string SpillFolder => Path.Combine(_sessionFolder, _sessionId + ".spill");

    private int TimeoutSeconds => _settings.EffectiveTimeoutSeconds;

    /// <summary>
    ///     Sets the loop limit and the profile name its <c>loop</c> diagnostics lines carry: once the model has made
    ///     the same call (same tool, same arguments) <paramref name="limit" /> times in a row, each further identical call is
    ///     not run. Null means no call is stopped.
    /// </summary>
    public void SetLoopLimit(int? limit, string? profileName)
    {
        _repeats.SetLimit(limit, profileName);
    }

    /// <summary>
    ///     Starts a new count of identical consecutive calls; the turn loop calls it at the start of every turn.
    /// </summary>
    public void ResetRepeats()
    {
        _repeats.Reset();
    }

    /// <summary>
    ///     Called once as each call's result is final, on every path (success, error, a gate or hook block, a stopped repeat,
    ///     a timeout, a cancellation): text to append to the result on a line of its own (the agent's unread session-chat
    ///     messages as a context block), or null to add nothing. It is appended after truncation and before
    ///     <see cref="CallCompleted" />, so observers see it. Concurrent calls ask it concurrently; an exception adds nothing.
    /// </summary>
    public Func<string?>? ResultSuffix { get; set; }

    /// <summary>Root's suffix, with the original editor submissions kept apart from model-facing text.</summary>
    internal Func<(string? Text, long Order, string[]? Steers)>? ResultSuffixWithSteers { get; set; }

    /// <summary>Consumes local metadata for committed results, in delivery order rather than parallel call order.</summary>
    internal string[] TakeResultSteers(IEnumerable<string> callIds)
    {
        if (_resultSteers.IsEmpty)
        {
            return [];
        }

        var batches = new List<(long Order, string[] Inputs)>();
        foreach (var id in callIds)
        {
            if (_resultSteers.TryRemove(id, out var batch))
            {
                batches.Add(batch);
            }
        }

        return batches.OrderBy(batch => batch.Order).SelectMany(batch => batch.Inputs).ToArray();
    }

    /// <summary>Discards suffixes that were not part of a committed round.</summary>
    internal void ClearUncommittedResultSteers()
    {
        if (!_resultSteers.IsEmpty)
        {
            _resultSteers.Clear();
        }
    }

    /// <summary>
    ///     Raised with the plan's full path after a plan-mode <c>write</c> call inside <see cref="ModeGate.PlanScope" /> ran and its
    ///     result does not start with <c>error:</c>. Write calls are sequenced, so raises are serial.
    /// </summary>
    public event Action<string>? PlanWritten;

    /// <summary>
    ///     Raised for each call just before its tool is invoked: after validation, the mode gate and <c>PreToolUse</c>, so
    ///     it carries the arguments the tool runs with, including a hook's <c>updatedInput</c>. A call that never
    ///     starts (a stopped repeat, invalid arguments, a gate or <c>PreToolUse</c> block, conflicting <c>updatedInput</c>,
    ///     canceled while waiting for its turn) is not reported here. Concurrent calls raise it concurrently; exceptions
    ///     are swallowed.
    /// </summary>
    public event Action<ToolCallStarted>? CallStarted;

    /// <summary>
    ///     Raised once per call with its final result, after the tool's <see cref="ToolFunction.InvocationCompleted" />, on
    ///     every path including cancellation. Only while this event has an observer is a <c>Write</c>/<c>Edit</c>
    ///     target's text read before and after the tool runs, within the <see cref="DisplayReadBudget" /> given to the
    ///     constructor. Concurrent calls raise it concurrently; exceptions are swallowed.
    /// </summary>
    public event Action<ToolCallCompleted>? CallCompleted;

    public async ValueTask<object?> InvokeAsync(FunctionInvocationContext context, CancellationToken cancellationToken)
    {
        var debug = _logger.IsEnabled(LogLevel.Debug);
        var started = debug ? Stopwatch.GetTimestamp() : 0;
        var report = CallStarted != null || CallCompleted != null || debug ? new CallReport() : null;
        object? result;
        var finished = false;
        try
        {
            result = await InvokeCoreAsync(context, report, cancellationToken);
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

        result = AppendSuffix(context, result);
        if (report != null)
        {
            Finish(context, report, result, finished, debug, started);
        }

        return result;
    }

    /// <summary>
    ///     The result with <see cref="ResultSuffix" />'s text on a line of its own after it; the result as it is when there
    ///     is no suffix, or asking for it fails.
    /// </summary>
    private object? AppendSuffix(FunctionInvocationContext context, object? result)
    {
        (string? Text, long Order, string[]? Steers) suffix;
        try
        {
            suffix = ResultSuffixWithSteers?.Invoke() ?? (ResultSuffix?.Invoke(), 0, null);
        }
        catch
        {
            // The suffix never changes a call.
            return result;
        }

        if (string.IsNullOrEmpty(suffix.Text))
        {
            return result;
        }

        var text = ResultToString(result);
        if (suffix.Steers is { Length: > 0 } steers && context.CallContent?.CallId is { } callId)
        {
            _resultSteers[callId] = (suffix.Order, steers);
        }

        return text.Length == 0 ? suffix.Text : text.EndsWith('\n') ? text + suffix.Text : text + "\n" + suffix.Text;
    }

    /// <summary>
    ///     The call's result text and outcome, computed once for the <see cref="CallCompleted" /> observers and the
    ///     <c>Debug</c> event alike. Neither display nor logging ever changes a call: a failure here is swallowed.
    /// </summary>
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

    /// <summary>The call's <c>Debug</c> event: its tool, outcome and duration, never its arguments or result.</summary>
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

    /// <summary>
    ///     The outcome a finished call decided earlier (a block or a stopped repeat); otherwise failed for an <c>error:</c>
    ///     result and succeeded for any other.
    /// </summary>
    private static ToolCallOutcome CompletedOutcome(CallReport report, string text, bool finished)
    {
        // When InvocationCompleted throws, its error replaces the result, so a block decided earlier no longer applies.
        if (finished && report.Outcome is { } decided)
        {
            return decided;
        }

        return text.StartsWith("error:", StringComparison.Ordinal) ? ToolCallOutcome.Failed : ToolCallOutcome.Succeeded;
    }

    /// <summary>Raises <see cref="CallCompleted" /> with the text and outcome <see cref="Finish" /> computed.</summary>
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

    /// <summary>
    ///     Records that the gate, a hook or the loop limit blocked the call, with the reason <see cref="CallCompleted" /> reports.
    /// </summary>
    private static void MarkBlocked(CallReport? report, ToolCallOutcome outcome, string reason)
    {
        if (report != null)
        {
            report.Outcome = outcome;
            report.Reason = reason;
        }
    }

    /// <summary>
    ///     The gate's reason: its result without the <c>tool call blocked: </c> or <c>error: </c> prefix.
    /// </summary>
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

    /// <summary>
    ///     The full path of a <c>Write</c>/<c>Edit</c>/<c>Delete</c> call's absolute <c>file_path</c>; null for any other call.
    /// </summary>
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

    /// <summary>
    ///     Builds the PreToolUse/PostToolUse hook context. With a sub-agent identity the context carries the same five
    ///     identity values as that child's SubagentStop; without one it carries this session's id and transcript.
    /// </summary>
    private HookContext ToolHookContext(string toolName, AIFunctionArguments arguments)
    {
        return new HookContext(
            AgentIdentity?.SessionId ?? _sessionId,
            AgentIdentity?.TranscriptPath ?? Path.Combine(_sessionFolder, _sessionId + ".jsonl"),
            Gate?.ProjectRoot ?? Directory.GetCurrentDirectory(),
            Gate?.Mode.ToPermissionMode(),
            toolName,
            MeaiJson.ArgumentsToElement(arguments),
            AgentId: AgentIdentity?.AgentId,
            AgentTranscriptPath: AgentIdentity?.AgentTranscriptPath,
            AgentType: AgentIdentity?.AgentType);
    }

    private async ValueTask<object?> InvokeCoreAsync(FunctionInvocationContext context, CallReport? report, CancellationToken cancellationToken)
    {
        IDisposable? turn = null;
        try
        {
            // 0. Write/exec calls of one assistant message run one at a time, in call order; read calls pass straight through.
            turn = await Sequencer.EnterAsync(context, cancellationToken);

            return await RunPipelineAsync(new PipelineCall(context, report, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return "error: canceled";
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

    /// <summary>
    ///     The pipeline once the call has its turn: each step either ends the call with its result or passes it on.
    /// </summary>
    private async Task<string> RunPipelineAsync(PipelineCall call)
    {
        // 0a. A call the model already made loopLimit times in a row runs nothing below.
        if (StopRepeatedCall(call) is { } stopped)
        {
            return stopped;
        }

        // 1. Validate arguments against the tool's JSON Schema. 2. Mode gate.
        if (CheckArguments(call) is { } rejected)
        {
            return rejected;
        }

        // 3. PreToolUse hook execution.
        if (await RunPreToolUseAsync(call) is { } blocked)
        {
            return blocked;
        }

        // 3a. Report the call with the input that runs, and keep a Write/Edit/Delete target's text for its diff.
        await ReportStartedAsync(call);

        // 4. Invoke with timeout. 5. Check a written file's syntax and truncate/spill the output.
        var output = await RunToolAsync(call);

        // 6. PostToolUse hook execution.
        var postResult = await RunPostToolUseAsync(call, output.Text);

        // 6a. Report a completed plan write to the turn loop only if PostToolUse did not block.
        ReportPlanWrite(call, output, postResult);

        if (postResult?.IsBlocked == true)
        {
            MarkBlocked(call.Report, ToolCallOutcome.BlockedByHook, BlockReason(postResult));
        }

        // 7. Result composition.
        return ComposeResult(output, call.PreToolUse, postResult);
    }

    /// <summary>
    ///     Stops a call the model already made <c>loopLimit</c> times in a row, with a <c>loop</c> diagnostics line: the
    ///     <c>tool call blocked:</c> notice it returns, or null when the call runs.
    /// </summary>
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

    /// <summary>
    ///     Validates the call's arguments against the tool's JSON Schema, then asks the mode gate, whose block returns
    ///     <c>tool call blocked:</c>, never a turn failure. Null when the call may run.
    /// </summary>
    private string? CheckArguments(PipelineCall call)
    {
        var schemaError = Validate(call.Function, call.Arguments);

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

    /// <summary>
    ///     Runs the PreToolUse hooks: a block or conflicting <c>updatedInput</c> ends the call, and an <c>updatedInput</c>
    ///     replaces the arguments, which are validated and gated again. Null when the call may run.
    /// </summary>
    private async Task<string?> RunPreToolUseAsync(PipelineCall call)
    {
        if (HookRunner == null)
        {
            return null;
        }

        var preContext = ToolHookContext(call.Function.Name, call.Arguments);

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

    /// <summary>
    ///     Reports the call as it runs and, while <see cref="CallCompleted" /> has an observer, keeps a Write/Edit/Delete
    ///     target's text for its diff.
    /// </summary>
    private async Task ReportStartedAsync(PipelineCall call)
    {
        if (call.Report is not { } report)
        {
            return;
        }

        report.Started = true;
        Raise(CallStarted, new ToolCallStarted(call.Context, call.Function, call.Arguments));

        // Deleting a symbolic link removes the link, not the text a read would follow it to.
        if (CallCompleted != null && EditTarget(call.Function, call.Arguments) is { } target && !(call.Function.Name == DeleteTool.Name && IsLink(target)))
        {
            var before = await _displayReads.ReadTextAsync(target, missingIsNull: true, call.CancellationToken);

            if (before.Succeeded)
            {
                report.TargetPath = target;
                report.Before = before.Text;
            }
        }
    }

    /// <summary>
    ///     Invokes the tool with its timeout. After a non-<c>error:</c> result the target is read again for its diff and a
    ///     written file's syntax is checked; the feedback is appended to the output.
    /// </summary>
    private async Task<ToolOutput> RunToolAsync(PipelineCall call)
    {
        var output = await InvokeWithTimeoutAsync(call.Function, call.Arguments, call.CancellationToken);
        var succeeded = !output.StartsWith("error:", StringComparison.Ordinal);
        if (succeeded)
        {
            await ReadChangeAsync(call);
        }

        var syntaxFeedback = succeeded
            ? await CheckSyntaxAsync(call.Function, call.Arguments, call.CancellationToken)
            : string.Empty;

        // Only ordinary output is truncated/spilled; syntax feedback stays complete for hooks and the model. A tool that
        // keeps this call's output whole bounds it itself.
        var preserve = succeeded && call.Function is ToolFunction { PreserveSuccessfulResult: true };
        var whole = succeeded && call.Function is ToolFunction tool && tool.KeepsWholeOutput(call.Arguments);
        if (!preserve && !whole)
        {
            var truncation = call.Function is ToolFunction fn ? fn.Truncation : ToolTruncation.Head;
            output = Truncate(output, call.Context.CallContent?.CallId, truncation);
        }

        if (syntaxFeedback.Length > 0)
        {
            output = output.TrimEnd('\r', '\n') + "\n" + syntaxFeedback;
        }

        return new ToolOutput(output, succeeded, preserve);
    }

    /// <summary>
    ///     Reads the target kept by <see cref="ReportStartedAsync" /> again, so the report carries the file's change.
    /// </summary>
    private async Task ReadChangeAsync(PipelineCall call)
    {
        var report = call.Report;
        if (report?.TargetPath is not { } changed)
        {
            return;
        }

        // A deleted file reads as missing and diffs as all of its lines removed.
        var deleted = call.Function.Name == DeleteTool.Name;
        var after = await _displayReads.ReadTextAsync(changed, deleted, call.CancellationToken);

        if (after.Succeeded && (after.Text != null || (deleted && report.Before != null)))
        {
            report.Change = new ToolFileChange(changed, report.Before, after.Text ?? string.Empty);
        }
    }

    /// <summary>
    ///     Runs the PostToolUse hooks on the output; null without hooks or when they fail unexpectedly.
    /// </summary>
    private async Task<MergedHookResult?> RunPostToolUseAsync(PipelineCall call, string output)
    {
        if (HookRunner == null)
        {
            return null;
        }

        try
        {
            var postContext = ToolHookContext(call.Function.Name, call.Arguments) with { ToolResponse = output };

            return await HookRunner.RunHooksAsync("PostToolUse", postContext, call.CancellationToken);
        }
        catch (OperationCanceledException) when (call.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Unexpected PostToolUse execution failure does not discard tool output.
            return null;
        }
    }

    /// <summary>
    ///     Raises <see cref="PlanWritten" /> for a successful plan-mode write inside the plan scope that PostToolUse did not
    ///     block.
    /// </summary>
    private void ReportPlanWrite(PipelineCall call, ToolOutput output, MergedHookResult? postResult)
    {
        if (Gate != null && postResult?.IsBlocked != true &&
            output.Succeeded &&
            Gate.PlanWritePath(call.Function, call.Arguments) is { } plan)
        {
            PlanWritten?.Invoke(Path.GetFullPath(plan, Gate.ProjectRoot));
        }
    }

    /// <summary>
    ///     The result the model sees: the output, then a PostToolUse block reason and each hook's <c>additionalContext</c>,
    ///     one per line; the output alone when there is nothing to add.
    /// </summary>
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

    /// <summary>
    ///     A blocking hook's reason, or a generic one when it gave none.
    /// </summary>
    private static string BlockReason(MergedHookResult result)
    {
        return !string.IsNullOrWhiteSpace(result.Reason) ? result.Reason : "Hook execution blocked";
    }

    /// <summary>
    ///     A hook's <c>updatedInput</c> object as the arguments the tool runs with.
    /// </summary>
    private static AIFunctionArguments ToArguments(JsonElement updatedInput)
    {
        var arguments = new AIFunctionArguments();
        foreach (var property in updatedInput.EnumerateObject())
        {
            arguments[property.Name] = ConvertJsonElement(property.Value);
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
            // The turn was canceled; the call reports that, as for any later step.
            throw;
        }
        catch (Exception ex)
        {
            // A completed mutation must remain successful even if reading or native parsing fails.
            return $"Syntax-check warning for {filePath}: {DisplayText.OneLine(ex.Message)}";
        }
    }

    private async Task<string> InvokeWithTimeoutAsync(AIFunction function, AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        // Managed tools own their cancellation cleanup; wait for it before releasing session resources.
        if (function is ToolFunction { ManagesOwnTimeout: true })
        {
            return ResultToString(await function.InvokeAsync(arguments, cancellationToken));
        }

        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        callCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        var invocation = function.InvokeAsync(arguments, callCts.Token).AsTask();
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

    private string? Validate(AIFunction function, AIFunctionArguments arguments)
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
            instance = MeaiJson.ArgumentsToElement(arguments);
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

    /// <summary>The schema error for the first argument that has no JSON form, naming its type.</summary>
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
        // Only error-carrying nodes of subschemas that decided the failure are candidates (see Decides); when none is
        // left, every error-carrying node is. Applicators (e.g. "properties") report a generic summary at a shallower
        // location than the keyword that actually failed, so the deepest instance location picks the node; its message
        // prefers an enum (see EnumError) and falls back to the node's first error.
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

    /// <summary>
    ///     False when an ancestor of the node at <paramref name="path" />/<paramref name="location" /> reached it through
    ///     <c>not</c>, <c>if</c>, <c>then</c>, <c>else</c> or <c>contains</c>, or through an <c>anyOf</c>/<c>oneOf</c> with a
    ///     valid branch at the ancestor's location.
    /// </summary>
    private static bool Decides(string path, string location, IReadOnlyList<SchemaNode> all)
    {
        // The list output keeps errors of subschemas that did not decide the result, and their deeper location would
        // otherwise win: not, if and a failing branch of a passing anyOf/oneOf did not decide the failure (a not
        // subschema's errors would even suggest the forbidden value). then/else and contains are dropped as well, even
        // when they decided, so their owner's summary is reported (then/else complete the EnumError never-searched set).
        // Ancestors match by path and location, because items/contains repeat a path per item.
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

    /// <summary>
    ///     Whether <paramref name="ancestor" /> lies above the node at <paramref name="path" />, at or above its
    ///     <paramref name="location" />.
    /// </summary>
    private static bool IsAncestor(SchemaNode ancestor, string path, string location)
    {
        return path.StartsWith(ancestor.Path + "/", StringComparison.Ordinal) &&
               (location == ancestor.Location || location.StartsWith(ancestor.Location + "/", StringComparison.Ordinal));
    }

    /// <summary>
    ///     Whether the <c>anyOf</c>/<c>oneOf</c> (<paramref name="keyword" />) at <paramref name="ancestor" /> has a valid
    ///     branch at the ancestor's location.
    /// </summary>
    private static bool HasValidBranch(SchemaNode ancestor, string keyword, IReadOnlyList<SchemaNode> all)
    {
        return all.Any(sibling => sibling.Node.IsValid && sibling.Location == ancestor.Location &&
                                  ChildEdge(ancestor.Path, sibling.Path) == keyword);
    }

    /// <summary>
    ///     Finds the <c>enum</c> error of <paramref name="node" />, or of a subschema whose failure made it fail, at the same
    ///     instance location; null when there is none.
    /// </summary>
    private static string? EnumError(EvaluationResults node, IReadOnlyList<EvaluationResults> all)
    {
        // The enum message names the allowed values, so it beats a sibling keyword's message ("type") or an
        // applicator summary ("anyOf"). The list output also keeps errors of subschemas that did not decide the result
        // (a failing branch of a passing anyOf, a not/if subschema), so only edges where a failing child always fails
        // the parent are followed: $ref, allOf/<i>, and anyOf/<i> or oneOf/<i> when every branch failed.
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

    /// <summary>
    ///     Returns the keyword of a direct <c>$ref</c>, <c>allOf/&lt;i&gt;</c>, <c>anyOf/&lt;i&gt;</c> or <c>oneOf/&lt;i&gt;</c>
    ///     child path of <paramref name="parentPath" />, or null for any other path.
    /// </summary>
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

    /// <summary>
    ///     Truncates output to <c>tools.maxResultChars</c>, saving the full text to <c>&lt;sessionId&gt;.spill/&lt;callId&gt;.txt</c>.
    ///     <see cref="ToolTruncation.Head" /> keeps the first <c>max</c> characters; <see cref="ToolTruncation.HeadAndTail" />
    ///     (used by shell tools) keeps a leading slice (20%, extended to hold an <c>error:</c> first line when it fits in half
    ///     the budget) and the trailing slice (the rest of <c>max</c>), with the truncation marker in between so errors, test
    ///     summaries and the trailing <c>exit code: &lt;n&gt;</c> line stay visible.
    /// </summary>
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

        var kept = output[..max];
        var shown = max.ToString(CultureInfo.InvariantCulture);

        return spillPath is not null
            ? $"{kept}\n[output truncated: showing {shown} of {total} characters; full output saved to {spillPath}]"
            : $"{kept}\n[output truncated: showing {shown} of {total} characters; full output could not be saved: {spillError}]";
    }

    /// <summary>
    ///     Writes <c>&lt;callId&gt;.txt</c>, or <c>&lt;callId&gt;-&lt;guid&gt;.txt</c> when that name is taken: call ids are only
    ///     unique per protocol client, and an earlier transcript message may still point at the existing file.
    /// </summary>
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

    private static object? ConvertJsonElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt32(out var i) ? i : element.TryGetInt64(out var l) ? l : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => element.Clone()
        };
    }

    /// <summary>A node of a schema evaluation, with its evaluation path and instance location as text.</summary>
    private readonly record struct SchemaNode(EvaluationResults Node, string Path, string Location);

    /// <summary>
    ///     One observed call's state through the pipeline; only created while a call event has an observer.
    /// </summary>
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

    /// <summary>
    ///     One call on its way through the pipeline: the arguments it runs with, which a hook's <c>updatedInput</c> replaces,
    ///     and the PreToolUse result whose <c>additionalContext</c> its result carries.
    /// </summary>
    private sealed class PipelineCall
    {
        public PipelineCall(FunctionInvocationContext context, CallReport? report, CancellationToken cancellationToken)
        {
            Context = context;
            Report = report;
            CancellationToken = cancellationToken;
            Function = context.Function;
            Arguments = context.Arguments ?? new AIFunctionArguments();
            if (report != null)
            {
                report.Arguments = Arguments;
            }
        }

        public FunctionInvocationContext Context { get; }

        public CallReport? Report { get; }

        public CancellationToken CancellationToken { get; }

        public AIFunction Function { get; }

        public AIFunctionArguments Arguments { get; private set; }

        public MergedHookResult? PreToolUse { get; set; }

        /// <summary>
        ///     Runs the call with a hook's <c>updatedInput</c> from here on, and reports it with those arguments.
        /// </summary>
        public void ReplaceArguments(AIFunctionArguments arguments)
        {
            Arguments = arguments;
            Context.Arguments = arguments;
            if (Report != null)
            {
                Report.Arguments = arguments;
            }
        }
    }

    /// <summary>
    ///     The tool's output as hooks and the model see it, whether the tool succeeded, and whether the output was kept whole.
    /// </summary>
    private sealed record ToolOutput(string Text, bool Succeeded, bool Preserved);
}
