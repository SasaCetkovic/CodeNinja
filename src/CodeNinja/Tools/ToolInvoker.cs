using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using Json.Schema;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
/// The tool-call choke point, installed as FICC's <c>FunctionInvoker</c> (AD-7).
/// Order: sequence write/exec calls → stop a call the model already made <c>loopLimit</c> times in a row
/// (<see cref="SetLoopLimit"/>), which returns a <c>tool call blocked:</c> notice and writes a <c>loop</c> diagnostics
/// line, skipping validation, the gate, the hooks and the tool (its <see cref="ToolFunction.InvocationCompleted"/> and
/// <see cref="CallCompleted"/> still run, as on every path) → validate arguments against the tool's JSON Schema →
/// mode gate → PreToolUse hooks → re-validate/re-gate if updatedInput → report the call as it runs
/// (<see cref="CallStarted"/>) and, with a <see cref="CallCompleted"/> observer, read a Write/Edit target's text within
/// the invoker's <see cref="DisplayReadBudget"/>
/// → invoke (with timeout) → read that target again after a non-<c>error:</c> result → check successful Write/Edit syntax →
/// truncate/spill ordinary output → append syntax feedback → PostToolUse hooks →
/// report a successful plan-mode write inside the plan scope (<see cref="PlanWritten"/>) only if PostToolUse did not block →
/// append block reason and additionalContext → the tool's <see cref="ToolFunction.InvocationCompleted"/> → report the
/// final result (<see cref="CallCompleted"/>), on every path.
/// Every failure becomes a result string starting with <c>error:</c>, while gate blocks, PreToolUse hook blocks and
/// stopped repeats return <c>tool call blocked:</c>; nothing throws into FICC and
/// <see cref="FunctionInvocationContext.Terminate"/> is never set.
/// The call reports are display-only: an observer's exception is swallowed, and a file read that fails, is over the
/// budget's limits or is not started because too many are still running only drops the
/// <see cref="ToolCallCompleted.Change"/>, so observing never changes a call or its result.
/// </summary>
public sealed class ToolInvoker
{
    private readonly string _sessionFolder;
    private readonly string _sessionId;
    private readonly ToolSettings _settings;
    private readonly ConcurrentDictionary<string, JsonSchema> _schemaCache = new(StringComparer.Ordinal);
    private readonly WriteSequencer _sequencer;
    private readonly ModeGate? _gate;
    private readonly HookRunner? _hookRunner;
    private readonly ISyntaxChecker _syntaxChecker;
    private readonly HookAgentIdentity? _agentIdentity;
    private readonly DisplayReadBudget _displayReads;
    private readonly IHookDiagnostics? _diagnostics;
    private readonly RepeatedCallGuard _repeats = new();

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
        ModeGate? gate = null,
        HookRunner? hookRunner = null,
        WriteSequencer? sequencer = null,
        ISyntaxChecker? syntaxChecker = null,
        HookAgentIdentity? agentIdentity = null,
        DisplayReadBudget? displayReads = null,
        IHookDiagnostics? diagnostics = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _sessionFolder = sessionFolder;
        _sessionId = sessionId;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _gate = gate;
        _hookRunner = hookRunner;
        _sequencer = sequencer ?? new WriteSequencer(TimeSpan.FromSeconds(TimeoutSeconds));
        _syntaxChecker = syntaxChecker ?? new SyntaxChecker();
        _agentIdentity = agentIdentity;
        _displayReads = displayReads ?? DisplayReadBudget.Shared;
        _diagnostics = diagnostics;
    }

    /// <summary>
    /// The current profile's <c>loopLimit</c>; null (the default) means no call is stopped.
    /// </summary>
    public int? LoopLimit => _repeats.Limit;

    /// <summary>
    /// Sets the loop limit and the profile name its <c>loop</c> diagnostics lines carry (FR29): once the model has made
    /// the same call (same tool, same arguments) <paramref name="limit"/> times in a row, each further identical call is
    /// not run. Null means no call is stopped.
    /// </summary>
    public void SetLoopLimit(int? limit, string? profileName) => _repeats.SetLimit(limit, profileName);

    /// <summary>
    /// Starts a new count of identical consecutive calls; the turn loop calls it at the start of every turn.
    /// </summary>
    public void ResetRepeats() => _repeats.Reset();

    /// <summary>
    /// The write sequencer ordering non-read calls; never null.
    /// </summary>
    public WriteSequencer Sequencer => _sequencer;

    /// <summary>
    /// The mode gate consulted after validation; null means every call is allowed.
    /// </summary>
    public ModeGate? Gate => _gate;

    /// <summary>
    /// The hook runner consulted for PreToolUse and PostToolUse hooks; null means no hooks are run.
    /// </summary>
    public HookRunner? HookRunner => _hookRunner;

    /// <summary>
    /// Sub-agent hook identity (AD-8) used for PreToolUse/PostToolUse; null for a root session, whose tool hooks carry
    /// its own <c>session_id</c>/<c>transcript_path</c> and no <c>agent_*</c> fields.
    /// </summary>
    public HookAgentIdentity? AgentIdentity => _agentIdentity;

    /// <summary>
    /// Raised with the plan's full path after a plan-mode <c>write</c> call inside <see cref="ModeGate.PlanScope"/> ran and its
    /// result does not start with <c>error:</c> (FR17). Write calls are sequenced, so raises are serial.
    /// </summary>
    public event Action<string>? PlanWritten;

    /// <summary>
    /// Raised for each call just before its tool is invoked: after validation, the mode gate and <c>PreToolUse</c>, so
    /// it carries the arguments the tool runs with, including a hook's <c>updatedInput</c> (FR21). A call that never
    /// starts (a stopped repeat, invalid arguments, a gate or <c>PreToolUse</c> block, conflicting <c>updatedInput</c>,
    /// cancelled while waiting for its turn) is not reported here. Concurrent calls raise it concurrently; exceptions
    /// are swallowed.
    /// </summary>
    public event Action<ToolCallStarted>? CallStarted;

    /// <summary>
    /// Raised once per call with its final result, after the tool's <see cref="ToolFunction.InvocationCompleted"/>, on
    /// every path including cancellation (FR21). Only while this event has an observer is a <c>Write</c>/<c>Edit</c>
    /// target's text read before and after the tool runs, within the <see cref="DisplayReadBudget"/> given to the
    /// constructor (<see cref="DisplayReadBudget.Shared"/> by default). Concurrent calls raise it concurrently; exceptions
    /// are swallowed.
    /// </summary>
    public event Action<ToolCallCompleted>? CallCompleted;

    /// <summary>
    /// Folder that receives full outputs of truncated results.
    /// </summary>
    public string SpillFolder => Path.Combine(_sessionFolder, _sessionId + ".spill");

    /// <summary>
    /// One observed call's state through the pipeline; only created while a call event has an observer.
    /// </summary>
    private sealed class CallReport
    {
        public AIFunctionArguments? Arguments;
        public bool Started;
        public ToolCallOutcome? Outcome;
        public string? Reason;
        public string? TargetPath;
        public string? Before;
        public ToolFileChange? Change;
    }

    public async ValueTask<object?> InvokeAsync(FunctionInvocationContext context, CancellationToken cancellationToken)
    {
        var report = CallStarted != null || CallCompleted != null ? new CallReport() : null;
        object? result;
        bool finished = false;
        try
        {
            result = await InvokeCoreAsync(context, report, cancellationToken).ConfigureAwait(false);
            if (context.Function is ToolFunction { InvocationCompleted: { } completed })
            {
                completed(context, result);
            }
            finished = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { result = "error: cancelled"; }
        catch (TimeoutException) { result = $"error: timed out after {TimeoutSeconds}s"; }
        catch (Exception ex) { result = $"error: {OneLine(ex.Message)}"; }

        if (report != null)
        {
            ReportCompleted(context, report, result, finished);
        }
        return result;
    }

    private void ReportCompleted(FunctionInvocationContext context, CallReport report, object? result, bool finished)
    {
        var observers = CallCompleted;
        if (observers == null)
        {
            return;
        }

        try
        {
            string text = ResultToString(result);
            // When InvocationCompleted throws, its error replaces the result, so a block decided earlier no longer applies.
            ToolCallOutcome outcome = finished && report.Outcome is { } decided ? decided
                : text.StartsWith("error:", StringComparison.Ordinal) ? ToolCallOutcome.Failed
                : ToolCallOutcome.Succeeded;
            string? reason = outcome is ToolCallOutcome.BlockedByGate or ToolCallOutcome.BlockedByHook
                or ToolCallOutcome.StoppedRepeated ? report.Reason : null;
            Raise(observers, new ToolCallCompleted(context, context.Function,
                report.Arguments ?? context.Arguments ?? new AIFunctionArguments(),
                report.Started, outcome, reason, text, report.Change));
        }
        catch
        {
            // Display never changes a call.
        }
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
    /// Records that the gate, a hook or the loop limit blocked the call, with the reason <see cref="CallCompleted"/> reports.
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
    /// The gate's reason: its result without the <c>tool call blocked: </c> or <c>error: </c> prefix.
    /// </summary>
    private static string GateReason(string blocked)
    {
        const string blockedPrefix = "tool call blocked: ";
        const string errorPrefix = "error: ";
        return blocked.StartsWith(blockedPrefix, StringComparison.Ordinal) ? blocked[blockedPrefix.Length..]
            : blocked.StartsWith(errorPrefix, StringComparison.Ordinal) ? blocked[errorPrefix.Length..]
            : blocked;
    }

    /// <summary>
    /// The full path of a <c>Write</c>/<c>Edit</c>/<c>Delete</c> call's absolute <c>file_path</c>; null for any other call.
    /// </summary>
    private static string? EditTarget(AIFunction function, AIFunctionArguments arguments)
    {
        if (function is not ToolFunction || function.Name is not (WriteTool.Name or EditTool.Name or DeleteTool.Name) ||
            ToolFunction.ToolAccess(function) != "write") return null;

        string? filePath = ToolArgs.GetString(arguments, "file_path");
        if (filePath == null || !Path.IsPathFullyQualified(filePath)) return null;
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
    /// Builds the PreToolUse/PostToolUse hook context. With a sub-agent identity the context carries the same five
    /// identity values as that child's SubagentStop (AD-8); without one it carries this session's id and transcript.
    /// </summary>
    private HookContext ToolHookContext(string toolName, AIFunctionArguments arguments) => new(
        SessionId: _agentIdentity?.SessionId ?? _sessionId,
        TranscriptPath: _agentIdentity?.TranscriptPath ?? Path.Combine(_sessionFolder, _sessionId + ".jsonl"),
        Cwd: _gate?.ProjectRoot ?? Directory.GetCurrentDirectory(),
        PermissionMode: _gate?.Mode.ToPermissionMode(),
        ToolName: toolName,
        ToolInput: new Dictionary<string, object?>(arguments),
        AgentId: _agentIdentity?.AgentId,
        AgentTranscriptPath: _agentIdentity?.AgentTranscriptPath,
        AgentType: _agentIdentity?.AgentType);

    private async ValueTask<object?> InvokeCoreAsync(FunctionInvocationContext context, CallReport? report,
        CancellationToken cancellationToken)
    {
        IDisposable? turn = null;
        try
        {
            // 0. Write/exec calls of one assistant message run one at a time, in call order (AD-6); read calls pass straight through.
            turn = await _sequencer.EnterAsync(context, cancellationToken).ConfigureAwait(false);

            var function = context.Function;
            var arguments = context.Arguments ?? new AIFunctionArguments();
            if (report != null) report.Arguments = arguments;

            // 0a. A call the model already made loopLimit times in a row runs nothing below (FR29).
            if (_repeats.Decide(context) is { Stopped: true } repeat)
            {
                MarkBlocked(report, ToolCallOutcome.StoppedRepeated,
                    $"repeated {repeat.Limit.ToString(CultureInfo.InvariantCulture)} times");
                WriteLoopDiagnostics(function.Name, repeat);
                return RepeatedCallGuard.BlockText(repeat.Limit);
            }

            // 1. Validate arguments against the tool's JSON Schema.
            string? schemaError = Validate(function, arguments);
            if (schemaError != null)
            {
                return $"error: invalid arguments for {function.Name}: {schemaError}";
            }

            // 2. Mode gate (AD-7): a block returns "tool call blocked:", never a turn failure.
            string? blocked = _gate?.Check(function, arguments);
            if (blocked != null)
            {
                MarkBlocked(report, ToolCallOutcome.BlockedByGate, GateReason(blocked));
                return blocked;
            }

            // 3. PreToolUse hook execution (AD-6).
            MergedHookResult? preResult = null;
            if (_hookRunner != null)
            {
                var preContext = ToolHookContext(function.Name, arguments);

                preResult = await _hookRunner.RunHooksAsync("PreToolUse", preContext, cancellationToken).ConfigureAwait(false);

                if (preResult.IsBlocked)
                {
                    string reason = !string.IsNullOrWhiteSpace(preResult.Reason) ? preResult.Reason : "Hook execution blocked";
                    MarkBlocked(report, ToolCallOutcome.BlockedByHook, reason);
                    return $"tool call blocked: {reason}";
                }

                if (preResult.HasInputConflict)
                {
                    return "error: conflicting updatedInput from hooks";
                }

                if (preResult.UpdatedInput.HasValue)
                {
                    var updatedArgs = new AIFunctionArguments();
                    foreach (var prop in preResult.UpdatedInput.Value.EnumerateObject())
                    {
                        updatedArgs[prop.Name] = ConvertJsonElement(prop.Value);
                    }
                    arguments = updatedArgs;
                    context.Arguments = arguments;
                    if (report != null) report.Arguments = arguments;

                    string? revalError = Validate(function, arguments);
                    if (revalError != null)
                    {
                        return $"error: invalid arguments for {function.Name}: {revalError}";
                    }

                    string? regateBlocked = _gate?.Check(function, arguments);
                    if (regateBlocked != null)
                    {
                        MarkBlocked(report, ToolCallOutcome.BlockedByGate, GateReason(regateBlocked));
                        return regateBlocked;
                    }
                }
            }

            // 3a. Report the call with the input that runs, and keep a Write/Edit/Delete target's text for its diff (FR21).
            if (report != null)
            {
                report.Started = true;
                Raise(CallStarted, new ToolCallStarted(context, function, arguments));
                // Deleting a symbolic link removes the link, not the text a read would follow it to.
                if (CallCompleted != null && EditTarget(function, arguments) is { } target &&
                    !(function.Name == DeleteTool.Name && IsLink(target)))
                {
                    var (read, before) = await _displayReads.TryReadTextAsync(target, missingIsNull: true, cancellationToken)
                        .ConfigureAwait(false);
                    if (read)
                    {
                        report.TargetPath = target;
                        report.Before = before;
                    }
                }
            }

            // 4. Invoke with timeout.
            string output = await InvokeWithTimeoutAsync(function, arguments, cancellationToken).ConfigureAwait(false);
            bool succeeded = !output.StartsWith("error:", StringComparison.Ordinal);
            if (succeeded && report?.TargetPath is { } changed)
            {
                // A deleted file reads as missing and diffs as all of its lines removed.
                bool deleted = function.Name == DeleteTool.Name;
                var (read, after) = await _displayReads.TryReadTextAsync(changed, missingIsNull: deleted, cancellationToken)
                    .ConfigureAwait(false);
                if (read && (after != null || (deleted && report.Before != null)))
                {
                    report.Change = new ToolFileChange(changed, report.Before, after ?? string.Empty);
                }
            }
            string syntaxFeedback = succeeded
                ? await CheckSyntaxAsync(function, arguments).ConfigureAwait(false)
                : string.Empty;

            // 5. Only ordinary output is truncated/spilled; syntax feedback stays complete for hooks and the model.
            bool preserve = succeeded && function is ToolFunction { PreserveSuccessfulResult: true };
            if (!preserve) output = Truncate(output, context.CallContent?.CallId);
            if (syntaxFeedback.Length > 0) output = output.TrimEnd('\r', '\n') + "\n" + syntaxFeedback;

            // 6. PostToolUse hook execution (AD-6).
            MergedHookResult? postResult = null;
            if (_hookRunner != null)
            {
                try
                {
                    var postContext = ToolHookContext(function.Name, arguments) with { ToolResponse = output };

                    postResult = await _hookRunner.RunHooksAsync("PostToolUse", postContext, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Unexpected PostToolUse execution failure does not discard tool output.
                }
            }

            // 6a. Report a completed plan write to the turn loop (FR17) only if PostToolUse did not block.
            if (_gate != null && postResult?.IsBlocked != true &&
                succeeded &&
                _gate.PlanWritePath(function, arguments) is { } plan)
            {
                PlanWritten?.Invoke(Path.GetFullPath(plan, _gate.ProjectRoot));
            }

            if (postResult?.IsBlocked == true)
            {
                MarkBlocked(report, ToolCallOutcome.BlockedByHook,
                    !string.IsNullOrWhiteSpace(postResult.Reason) ? postResult.Reason : "Hook execution blocked");
            }

            // 7. Result composition.
            bool hasAdditions = (postResult?.IsBlocked == true) ||
                                !string.IsNullOrWhiteSpace(preResult?.AdditionalContext) ||
                                !string.IsNullOrWhiteSpace(postResult?.AdditionalContext);

            if (!hasAdditions)
            {
                return output;
            }

            var parts = new List<string>();
            string trimmed = preserve ? output : output.TrimEnd('\r', '\n');
            if (!string.IsNullOrEmpty(trimmed))
            {
                parts.Add(trimmed);
            }

            if (postResult?.IsBlocked == true)
            {
                parts.Add(!string.IsNullOrWhiteSpace(postResult.Reason) ? postResult.Reason : "Hook execution blocked");
            }

            if (!string.IsNullOrWhiteSpace(preResult?.AdditionalContext))
            {
                parts.Add(preResult.AdditionalContext);
            }

            if (!string.IsNullOrWhiteSpace(postResult?.AdditionalContext))
            {
                parts.Add(postResult.AdditionalContext);
            }

            string composed = string.Join('\n', parts);
            // A rejected preserved result must not be mistaken for a successful transcript marker.
            return preserve && postResult?.IsBlocked == true ? "tool call blocked: " + composed : composed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return "error: cancelled";
        }
        catch (TimeoutException)
        {
            return $"error: timed out after {TimeoutSeconds}s";
        }
        catch (Exception ex)
        {
            return $"error: {OneLine(ex.Message)}";
        }
        finally
        {
            turn?.Dispose();
        }
    }

    private void WriteLoopDiagnostics(string tool, RepeatedCallGuard.Decision repeat)
    {
        try
        {
            _diagnostics?.Write("loop", new { tool, count = repeat.Count, limit = repeat.Limit, profile = repeat.Profile });
        }
        catch
        {
            // Diagnostics never change a call.
        }
    }

    private int TimeoutSeconds => _settings.TimeoutSeconds > 0 ? _settings.TimeoutSeconds : 120;

    private async Task<string> CheckSyntaxAsync(AIFunction function, AIFunctionArguments arguments)
    {
        if (function is not ToolFunction || function.Name is not (WriteTool.Name or EditTool.Name) ||
            ToolFunction.ToolAccess(function) != "write") return string.Empty;

        string? filePath = ToolArgs.GetString(arguments, "file_path");
        if (filePath == null || !Path.IsPathFullyQualified(filePath)) return string.Empty;

        try
        {
            if (!_syntaxChecker.SupportsPath(filePath)) return string.Empty;
            filePath = Path.GetFullPath(filePath);
            var diagnostics = await _syntaxChecker.CheckAsync(filePath).ConfigureAwait(false);
            if (diagnostics.Count == 0) return string.Empty;

            var lines = new List<string> { "Syntax check (one-based line/column; columns count UTF-16 code units):" };
            foreach (var diagnostic in diagnostics)
            {
                var location = diagnostic.Range.Start;
                lines.Add(FormattableString.Invariant($"{filePath}:{location.Line + 1}:{location.Column + 1}: {diagnostic.Kind} ({diagnostic.NodeType})"));
            }
            return string.Join('\n', lines);
        }
        catch (Exception ex)
        {
            // A completed mutation must remain successful even if reading or native parsing fails.
            return $"Syntax-check warning for {filePath}: {OneLine(ex.Message)}";
        }
    }

    private async Task<string> InvokeWithTimeoutAsync(AIFunction function, AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        // Managed tools own their cancellation cleanup; wait for it before releasing session resources.
        if (function is ToolFunction { ManagesOwnTimeout: true })
            return ResultToString(await function.InvokeAsync(arguments, cancellationToken).ConfigureAwait(false));

        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        callCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        Task<object?> invocation = function.InvokeAsync(arguments, callCts.Token).AsTask();
        try
        {
            // WaitAsync also bounds tools that ignore their token.
            object? result = await invocation.WaitAsync(callCts.Token).ConfigureAwait(false);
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

    private static string ResultToString(object? result) => result switch
    {
        null => string.Empty,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } je => je.GetString() ?? string.Empty,
        _ => JsonSerializer.Serialize(result, AIJsonUtilities.DefaultOptions)
    };

    private string? Validate(AIFunction function, AIFunctionArguments arguments)
    {
        JsonElement schemaElement = function.JsonSchema;
        if (schemaElement.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }

        string schemaText = schemaElement.GetRawText();
        var schema = _schemaCache.GetOrAdd(function.Name + "\n" + schemaText, _ => JsonSchema.Build(schemaElement));

        JsonElement instance = JsonSerializer.SerializeToElement(
            new Dictionary<string, object?>(arguments, StringComparer.Ordinal),
            AIJsonUtilities.DefaultOptions);

        var results = schema.Evaluate(instance, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (results.IsValid)
        {
            return null;
        }

        return OneLine(FirstError(results) ?? "arguments do not match the schema");
    }

    private static string? FirstError(EvaluationResults results)
    {
        // Only error-carrying nodes of subschemas that decided the failure are candidates (see Decides); when none is
        // left, every error-carrying node is. Applicators (e.g. "properties") report a generic summary at a shallower
        // location than the keyword that actually failed, so the deepest instance location picks the node; its message
        // prefers an enum (see EnumError) and falls back to the node's first error.
        var all = Flatten(results).ToList();
        var entries = all
            .Select(node => (Node: node, Path: node.EvaluationPath.ToString(), Location: node.InstanceLocation.ToString()))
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

        string message = EnumError(best.Node, all) ?? best.Node.Errors!.Values.First();
        return string.IsNullOrEmpty(best.Location) || best.Location == "#" ? message : $"{best.Location}: {message}";
    }

    /// <summary>
    /// False when an ancestor of the node at <paramref name="path"/>/<paramref name="location"/> reached it through
    /// <c>not</c>, <c>if</c>, <c>then</c>, <c>else</c> or <c>contains</c>, or through an <c>anyOf</c>/<c>oneOf</c> with a
    /// valid branch at the ancestor's location.
    /// </summary>
    private static bool Decides(string path, string location, IReadOnlyList<(EvaluationResults Node, string Path, string Location)> all)
    {
        // The list output keeps errors of subschemas that did not decide the result, and their deeper location would
        // otherwise win: not, if and a failing branch of a passing anyOf/oneOf did not decide the failure (a not
        // subschema's errors would even suggest the forbidden value). then/else and contains are dropped as well, even
        // when they decided, so their owner's summary is reported (then/else complete the EnumError never-searched set).
        // Ancestors match by path and location, because items/contains repeat a path per item.
        foreach (var ancestor in all)
        {
            if (!path.StartsWith(ancestor.Path + "/", StringComparison.Ordinal) ||
                !(location == ancestor.Location || location.StartsWith(ancestor.Location + "/", StringComparison.Ordinal)))
            {
                continue;
            }

            // Node paths end at a schema position, so the first segment after an ancestor's path is a keyword.
            string keyword = path[(ancestor.Path.Length + 1)..].Split('/')[0];
            if (keyword is "not" or "if" or "then" or "else" or "contains")
            {
                return false;
            }

            if (keyword is "anyOf" or "oneOf" &&
                all.Any(sibling => sibling.Node.IsValid && sibling.Location == ancestor.Location &&
                                   ChildEdge(ancestor.Path, sibling.Path) == keyword))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Finds the <c>enum</c> error of <paramref name="node"/>, or of a subschema whose failure made it fail, at the same
    /// instance location; null when there is none.
    /// </summary>
    private static string? EnumError(EvaluationResults node, IReadOnlyList<EvaluationResults> all)
    {
        // The enum message names the allowed values (DW-108), so it beats a sibling keyword's message ("type") or an
        // applicator summary ("anyOf"). The list output also keeps errors of subschemas that did not decide the result
        // (a failing branch of a passing anyOf, a not/if subschema), so only edges where a failing child always fails
        // the parent are followed: $ref, allOf/<i>, and anyOf/<i> or oneOf/<i> when every branch failed.
        if (node.Errors != null && node.Errors.TryGetValue("enum", out string? own))
        {
            return own;
        }

        string parentPath = node.EvaluationPath.ToString();
        string location = node.InstanceLocation.ToString();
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
    /// Returns the keyword of a direct <c>$ref</c>, <c>allOf/&lt;i&gt;</c>, <c>anyOf/&lt;i&gt;</c> or <c>oneOf/&lt;i&gt;</c>
    /// child path of <paramref name="parentPath"/>, or null for any other path.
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

        string[] rest = childPath[(parentPath.Length + 1)..].Split('/');
        if (rest is ["$ref"])
        {
            return "$ref";
        }

        return rest is [var keyword, var index] && keyword is "allOf" or "anyOf" or "oneOf" &&
               index.Length > 0 && index.All(char.IsAsciiDigit)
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
    /// Truncates output to <c>tools.maxResultChars</c>, saving the full text to <c>&lt;sessionId&gt;.spill/&lt;callId&gt;.txt</c>.
    /// </summary>
    public string Truncate(string output, string? callId)
    {
        int max = _settings.MaxResultChars;
        if (max <= 0 || output.Length <= max)
        {
            return output;
        }

        string kept = output[..max];
        string total = output.Length.ToString(CultureInfo.InvariantCulture);
        string shown = max.ToString(CultureInfo.InvariantCulture);

        try
        {
            Directory.CreateDirectory(SpillFolder);
            string spillPath = WriteSpillFile(SafeFileName(callId), output);
            return $"{kept}\n[output truncated: showing {shown} of {total} characters; full output saved to {spillPath}]";
        }
        catch (Exception ex)
        {
            return $"{kept}\n[output truncated: showing {shown} of {total} characters; full output could not be saved: {OneLine(ex.Message)}]";
        }
    }

    /// <summary>
    /// Writes <c>&lt;callId&gt;.txt</c>, or <c>&lt;callId&gt;-&lt;guid&gt;.txt</c> when that name is taken: call ids are only
    /// unique per protocol client, and an earlier transcript message may still point at the existing file.
    /// </summary>
    private string WriteSpillFile(string baseName, string output)
    {
        string path = Path.GetFullPath(Path.Combine(SpillFolder, baseName + ".txt"));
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
        string name = string.IsNullOrWhiteSpace(callId) ? Guid.CreateVersion7().ToString() : callId;
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static object? ConvertJsonElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt32(out int i) ? i : element.TryGetInt64(out long l) ? l : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => element.Clone()
    };
}
