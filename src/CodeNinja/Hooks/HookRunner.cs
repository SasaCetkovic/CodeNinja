using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using CodeNinja.Utilities;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Hooks;

/// <summary>
///     Central runner executing hook commands in parallel, streaming stdin JSON,
///     enforcing timeouts, terminating process trees, parsing stdout/stderr, and recording diagnostics.
/// </summary>
public class HookRunner
{
    private const RegexOptions _MatcherOptions = RegexOptions.IgnoreCase | RegexOptions.Singleline;

    private static readonly TimeSpan _matcherTimeout = TimeSpan.FromSeconds(1);

    /// <summary>Each configured matcher compiled once; null when the pattern is not a valid regex.</summary>
    private static readonly ConditionalWeakTable<HookMatcherEntry, CompiledMatcher> _matchers = new();

    private readonly JevAskBrake? _askBrake;
    private readonly IHookProcessExecutor _executor;
    private readonly ILogger<HookRunner> _logger;
    private readonly HookSettings _settings;

    /// <param name="askBrake">
    ///     The optional one-way brake: consulted only when a PreToolUse merge asks and <c>hooks.askDefault</c>
    ///     resolved it to allow; it can only turn that allow into a deny.
    /// </param>
    /// <param name="logger">Where each hook run's <c>hook</c> event goes.</param>
    public HookRunner(HookSettings? settings, IHookProcessExecutor executor, ILogger<HookRunner> logger, JevAskBrake? askBrake = null)
    {
        _settings = settings ?? new HookSettings();
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _askBrake = askBrake;
    }

    public HookRunner(Settings settings, IHookProcessExecutor executor, ILogger<HookRunner> logger, JevAskBrake? askBrake = null)
        : this(settings?.Hooks, executor, logger, askBrake)
    {
    }

    /// <summary>
    ///     Gets the configured matcher entries for a given event name (case-insensitive).
    /// </summary>
    private IReadOnlyList<HookMatcherEntry>? GetMatchersForEvent(string? eventName)
    {
        if (string.IsNullOrWhiteSpace(eventName))
        {
            return null;
        }

        return eventName.ToLowerInvariant() switch
        {
            "sessionstart" => _settings.SessionStart,
            "userpromptsubmit" => _settings.UserPromptSubmit,
            "pretooluse" => _settings.PreToolUse,
            "posttooluse" => _settings.PostToolUse,
            "stop" => _settings.Stop,
            "subagentstop" => _settings.SubagentStop,
            _ => null
        };
    }

    /// <summary>
    ///     Resolves all matching hook commands for an event and optional tool/source name in config precedence order.
    ///     Configured matchers are ignored for UserPromptSubmit and Stop events, which always match.
    /// </summary>
    private IReadOnlyList<HookCommandEntry> ResolveMatchingHooks(string eventName, string? target)
    {
        var matchers = GetMatchersForEvent(eventName);

        if (matchers == null || matchers.Count == 0)
        {
            return Array.Empty<HookCommandEntry>();
        }

        var ignoreMatcher = string.Equals(eventName, "userpromptsubmit", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(eventName, "stop", StringComparison.OrdinalIgnoreCase);

        return matchers
            .Where(entry => ignoreMatcher || IsMatcherMatch(entry, target))
            .SelectMany(entry => entry.Hooks ?? [])
            .Where(hook => !string.IsNullOrWhiteSpace(hook.Command))
            .ToList();
    }

    /// <summary>
    ///     A blank or <c>*</c> matcher matches everything; otherwise <c>^(matcher)$</c>, ignoring case, must match the whole
    ///     target within one second. A matcher that is no valid regex, or a match that times out, compares the target with
    ///     the matcher text, ignoring case.
    /// </summary>
    private static bool IsMatcherMatch(HookMatcherEntry entry, string? target)
    {
        var matcher = entry.Matcher;
        if (string.IsNullOrWhiteSpace(matcher) || matcher == "*")
        {
            return true;
        }

        if (target is null)
        {
            return false;
        }

        var pattern = _matchers.GetValue(entry, static e => new CompiledMatcher(e.Matcher!)).Pattern;
        try
        {
            if (pattern is not null)
            {
                return pattern.IsMatch(target);
            }
        }
        catch
        {
            // A match that timed out: fall through to the plain comparison.
        }

        return string.Equals(target, matcher, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Formats the JSON string streamed on stdin to the hook subprocess.
    /// </summary>
    private static string FormatStdin(string eventName, HookContext context)
    {
        var payload = new HookStdinPayload(
            context.SessionId,
            context.TranscriptPath,
            context.Cwd,
            context.EffectivePermissionMode,
            eventName,
            context.ToolName,
            SafeConvertObject(context.ToolInput),
            SafeConvertObject(context.ToolResponse),
            context.Prompt,
            context.Source,
            context.StopHookActive,
            context.AgentId,
            context.AgentTranscriptPath,
            context.AgentType);

        try
        {
            var node = JsonSerializer.SerializeToNode(payload, HookJsonContext.Default.HookStdinPayload) as JsonObject ?? new JsonObject();
            if (context.ExtraFields != null)
            {
                foreach (var (key, value) in context.ExtraFields)
                {
                    if (!node.ContainsKey(key))
                    {
                        node[key] = SafeConvertNode(value);
                    }
                }
            }

            return node.ToJsonString();
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or JsonException or ArgumentException or FormatException)
        {
            // Malformed parameters omitted or serialized safely
            var safePayload = new HookStdinPayload(
                context.SessionId,
                context.TranscriptPath,
                context.Cwd,
                context.EffectivePermissionMode,
                eventName,
                context.ToolName,
                Prompt: context.Prompt,
                Source: context.Source,
                StopHookActive: context.StopHookActive,
                AgentId: context.AgentId,
                AgentTranscriptPath: context.AgentTranscriptPath,
                AgentType: context.AgentType);

            return JsonSerializer.Serialize(safePayload, HookJsonContext.Default.HookStdinPayload);
        }
    }

    private static JsonNode? SafeConvertNode(object? obj)
    {
        if (obj == null)
        {
            return null;
        }

        try
        {
            return JsonFreeForm.ToNode(obj, unknownAsText: true);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or JsonException or ArgumentException or FormatException)
        {
            return JsonValue.Create(obj.ToString());
        }
    }

    private static JsonNode? SafeConvertObject(object? obj)
    {
        if (obj == null)
        {
            return null;
        }

        if (obj is string text)
        {
            return ParsedJsonOrText(text);
        }

        try
        {
            return JsonFreeForm.ToNode(obj, unknownAsText: true);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or JsonException or ArgumentException or FormatException)
        {
            return obj.ToString();
        }
    }

    /// <summary>A string holding a JSON object or array is parsed; any other string, or one that does not parse, is kept.</summary>
    private static JsonNode? ParsedJsonOrText(string text)
    {
        var trimmed = text.Trim();
        if ((trimmed.StartsWith("{") && trimmed.EndsWith("}")) ||
            (trimmed.StartsWith("[") && trimmed.EndsWith("]")))
        {
            try
            {
                return JsonFreeForm.ToNode(JsonSerializer.Deserialize(trimmed, CommonJsonContext.Default.JsonElement));
            }
            catch
            {
                return text;
            }
        }

        return text;
    }

    /// <summary>
    ///     Executes all matching hooks for the specified event in parallel, streams formatted stdin JSON,
    ///     enforces timeouts, maps process exit codes and output, emits diagnostic events, and merges decisions.
    /// </summary>
    public virtual async Task<MergedHookResult> RunHooksAsync(string eventName, HookContext context, CancellationToken cancellationToken = default)
    {
        var target = eventName.ToLowerInvariant() switch
        {
            "sessionstart" => context.Source,
            "userpromptsubmit" => null,
            "stop" => null,
            "pretooluse" or "posttooluse" => context.ToolName,
            "subagentstop" => context.AgentType,
            _ => context.Source ?? context.ToolName ?? context.Prompt
        };

        var matchingHooks = ResolveMatchingHooks(eventName, target);

        if (matchingHooks.Count == 0)
        {
            return MergedHookResult.Empty;
        }

        var stdinJson = FormatStdin(eventName, context);

        var tasks = matchingHooks.Select(hook => RunSingleHookAsync(hook, eventName, stdinJson, context, cancellationToken));
        var results = await Task.WhenAll(tasks);

        var merged = MergeResults(results);

        return await ApplyAskBrakeAsync(eventName, context, results, merged, cancellationToken);
    }

    /// <summary>
    ///     The one-way ask brake: for a PreToolUse merge whose raw decision is <c>ask</c> and whose effective decision
    ///     resolved to allow, a confident "risky" from Jev turns the result into a deny. Every other outcome, and every other
    ///     merge, is returned unchanged; nothing here can turn a deny into an allow.
    /// </summary>
    private async Task<MergedHookResult> ApplyAskBrakeAsync(
        string eventName,
        HookContext context,
        IReadOnlyList<HookResult> results,
        MergedHookResult merged,
        CancellationToken cancellationToken)
    {
        if (_askBrake == null
            || !string.Equals(eventName, "PreToolUse", StringComparison.OrdinalIgnoreCase)
            || merged.RawDecision != HookDecision.Ask
            || merged.EffectiveDecision != HookDecision.Allow)
        {
            return merged;
        }

        string? denyReason;
        try
        {
            // Judge the input that would actually run: a hook's updatedInput replaces the original arguments.
            object? toolInput = merged.UpdatedInput.HasValue ? merged.UpdatedInput.Value : context.ToolInput;
            var input = new AskBrakeInput(context.ToolName, FirstReason(results, HookDecision.Ask), toolInput);
            denyReason = await _askBrake.DenyReasonAsync(input, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The brake is fail-open: a failure leaves the allow default in place.
            return merged;
        }

        return denyReason == null
            ? merged
            : merged with { EffectiveDecision = HookDecision.Deny, Reason = denyReason };
    }

    /// <summary>The first non-blank reason among the results with <paramref name="decision" />, in config order.</summary>
    private static string? FirstReason(IReadOnlyList<HookResult> results, HookDecision decision)
    {
        return results.FirstOrDefault(r => r.Decision == decision && !string.IsNullOrWhiteSpace(r.Reason))?.Reason;
    }

    private async Task<HookResult> RunSingleHookAsync(
        HookCommandEntry hook,
        string eventName,
        string stdinJson,
        HookContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var output = await _executor.ExecuteAsync(
                hook.Command!,
                context.Cwd,
                stdinJson,
                hook.Timeout,
                cancellationToken);

            var result = ParseHookOutput(hook, eventName, output);
            LogDiagnostic(eventName, hook, result, output);

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var failedOutput = new HookProcessOutput(-1, string.Empty, ex.Message, TimedOut: false, TimeSpan.Zero);
            var result = HookResult.Failed(hook.Command ?? string.Empty, failedOutput, ex.Message);

            LogDiagnostic(eventName, hook, result, null);

            return result;
        }
    }

    /// <summary>
    ///     Maps one run to its result: a timeout or an exit code other than 0 and 2 is a non-blocking error, exit code 2
    ///     blocks with stderr as the reason, and exit code 0 is read from stdout.
    /// </summary>
    private static HookResult ParseHookOutput(HookCommandEntry hook, string eventName, HookProcessOutput output)
    {
        var command = hook.Command ?? string.Empty;

        // 1. Timeout -> non-blocking error, tree killed
        if (output.TimedOut)
        {
            return HookResult.Failed(command, output, output.Stderr);
        }

        // 2. Exit Code 2 -> Block decision (deny) with stderr as reason
        if (output.ExitCode == 2)
        {
            var reason = !string.IsNullOrWhiteSpace(output.Stderr)
                ? output.Stderr.Trim()
                : "Hook execution blocked";

            return HookResult.Completed(command, output, "blocked", HookDecision.Deny, reason);
        }

        // 3. Exit Code 0 -> Success; parse JSON stdout or fallback to plain-text additionalContext
        if (output.ExitCode == 0)
        {
            return ParseSuccessOutput(command, eventName, output);
        }

        // 4. Any other non-zero exit code -> Non-blocking error
        var errorReason = !string.IsNullOrWhiteSpace(output.Stderr)
            ? output.Stderr.Trim()
            : $"Hook exited with code {output.ExitCode}";

        return HookResult.Failed(command, output, errorReason);
    }

    /// <summary>Exit code 0: stdout holding a JSON object is read field by field, and any other stdout as plain text.</summary>
    private static HookResult ParseSuccessOutput(string command, string eventName, HookProcessOutput output)
    {
        using var document = ParseJsonOrNull(output.Stdout);
        if (document != null && document.RootElement.ValueKind == JsonValueKind.Object)
        {
            return HookJsonOutput.Read(document.RootElement, eventName).ToResult(command, output);
        }

        return PlainTextResult(command, eventName, output);
    }

    /// <summary>The parsed <paramref name="text" />; null when it is blank or not valid JSON.</summary>
    private static JsonDocument? ParseJsonOrNull(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(text);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    ///     Stdout that is not a JSON object: the fallback to plain-text additionalContext is only for SessionStart and
    ///     UserPromptSubmit; for other events (tools, stop), plain text stdout is ignored.
    /// </summary>
    private static HookResult PlainTextResult(string command, string eventName, HookProcessOutput output)
    {
        string? additionalContext = null;
        if ((string.Equals(eventName, "SessionStart", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(eventName, "UserPromptSubmit", StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrWhiteSpace(output.Stdout))
        {
            additionalContext = output.Stdout.Trim();
        }

        return HookResult.Completed(command, output, "success", additionalContext: additionalContext);
    }

    private void LogDiagnostic(string eventName, HookCommandEntry hook, HookResult result, HookProcessOutput? output)
    {
        _logger.HookRan(new HookRunFields(eventName, hook.Command, (long)result.Duration.TotalMilliseconds, result.Outcome, result.ExitCode, result.Reason, result.Stderr));
    }

    private MergedHookResult MergeResults(IReadOnlyList<HookResult> results)
    {
        if (results.Count == 0)
        {
            return MergedHookResult.Empty;
        }

        // 1. Decisions: deny beats ask, and ask beats allow
        var raw = TallyDecisions(results);

        // 2. Resolve Ask to askDefault (default allow)
        var effective = ResolveAsk(raw);

        // 3. AdditionalContext: joined in config order
        var contexts = results
            .Where(r => !string.IsNullOrWhiteSpace(r.AdditionalContext))
            .Select(r => r.AdditionalContext!.Trim())
            .ToList();

        var mergedContext = contexts.Count > 0 ? string.Join("\n", contexts) : null;

        // 4. UpdatedInput: detect conflict
        var inputs = results.Where(r => r.UpdatedInput.HasValue).Select(r => r.UpdatedInput!.Value).ToList();
        var hasConflict = inputs.Skip(1).Any(input => !JsonElement.DeepEquals(inputs[0], input));
        JsonElement? updatedInput = inputs.Count > 0 && !hasConflict ? inputs[0] : null;

        return new MergedHookResult(
            raw.Decision,
            effective.Decision,
            effective.Reason,
            mergedContext,
            updatedInput,
            hasConflict,
            results);
    }

    /// <summary>
    ///     The strongest decision among <paramref name="results" /> (deny, then ask, then allow; null when none decided) and
    ///     the first non-blank reason given with it, in config order.
    /// </summary>
    private static RawVerdict TallyDecisions(IReadOnlyList<HookResult> results)
    {
        if (results.Any(r => r.Decision == HookDecision.Deny))
        {
            return new RawVerdict(HookDecision.Deny, FirstReason(results, HookDecision.Deny));
        }

        if (results.Any(r => r.Decision == HookDecision.Ask))
        {
            return new RawVerdict(HookDecision.Ask, FirstReason(results, HookDecision.Ask));
        }

        return new RawVerdict(results.Any(r => r.Decision == HookDecision.Allow) ? HookDecision.Allow : null, null);
    }

    /// <summary>
    ///     The decision that applies: a deny keeps its reason, an ask follows <c>hooks.askDefault</c> (a deny then falls
    ///     back to a fixed reason), and everything else allows without a reason.
    /// </summary>
    private EffectiveVerdict ResolveAsk(RawVerdict raw)
    {
        if (raw.Decision == HookDecision.Deny)
        {
            return new EffectiveVerdict(HookDecision.Deny, raw.Reason);
        }

        if (raw.Decision == HookDecision.Ask &&
            string.Equals(_settings.AskDefault ?? "allow", "deny", StringComparison.OrdinalIgnoreCase))
        {
            return new EffectiveVerdict(HookDecision.Deny, raw.Reason ?? "Default ask action is deny");
        }

        return new EffectiveVerdict(HookDecision.Allow, null);
    }

    private static HookDecision? ParseDecisionString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().ToLowerInvariant();

        return normalized switch
        {
            "deny" or "block" => HookDecision.Deny,
            "allow" or "approve" => HookDecision.Allow,
            "ask" => HookDecision.Ask,
            _ => null
        };
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;

                    return true;
                }
            }
        }

        value = default;

        return false;
    }

    /// <summary>The first of <paramref name="names" /> present on <paramref name="element" />, ignoring case, whatever its kind.</summary>
    private static JsonElement? FirstProperty(JsonElement element, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyCaseInsensitive(element, name, out var value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>The first of <paramref name="names" /> present, when it is a string; otherwise null.</summary>
    private static string? StringProperty(JsonElement element, params ReadOnlySpan<string> names)
    {
        return FirstProperty(element, names) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }

    /// <summary>The first of <paramref name="names" /> present, when it is an object; otherwise null.</summary>
    private static JsonElement? ObjectProperty(JsonElement element, params ReadOnlySpan<string> names)
    {
        return FirstProperty(element, names) is { ValueKind: JsonValueKind.Object } value ? value : null;
    }

    /// <summary>The merged raw decision and the reason that goes with it.</summary>
    private readonly record struct RawVerdict(HookDecision? Decision, string? Reason);

    /// <summary>The decision that applies after <c>hooks.askDefault</c>, and its reason (null unless it denies).</summary>
    private readonly record struct EffectiveVerdict(HookDecision Decision, string? Reason);

    /// <summary>
    ///     The decision, reason, additionalContext and updatedInput a hook's JSON stdout sets. The top-level keys are read
    ///     first and <c>hookSpecificOutput</c>'s keys after them, each key overriding what an earlier one set; a key that is
    ///     missing or has the wrong kind leaves the earlier value. Keys match ignoring case, and of a key's spellings the
    ///     first one present is the one read.
    /// </summary>
    private sealed class HookJsonOutput
    {
        private string? _additionalContext;
        private HookDecision? _decision;
        private string? _reason;
        private JsonElement? _updatedInput;

        public static HookJsonOutput Read(JsonElement root, string eventName)
        {
            var fields = new HookJsonOutput();
            fields.ReadTopLevel(root);
            if (ObjectProperty(root, "hookSpecificOutput", "hook_specific_output") is { } specific)
            {
                fields.ReadHookSpecific(specific, eventName);
            }

            return fields;
        }

        public HookResult ToResult(string command, HookProcessOutput output)
        {
            var outcome = _decision switch
            {
                HookDecision.Deny => "blocked",
                HookDecision.Ask => "ask",
                HookDecision.Allow => "allow",
                _ => "success"
            };

            return HookResult.Completed(command, output, outcome, _decision, _reason, _additionalContext, _updatedInput);
        }

        private void ReadTopLevel(JsonElement root)
        {
            if (StringProperty(root, "decision") is { } decision)
            {
                _decision = ParseDecisionString(decision);
            }

            if (StringProperty(root, "permissionDecision", "permission_decision") is { } permissionDecision)
            {
                ApplyPermissionDecision(permissionDecision);
            }

            _reason = StringProperty(root, "reason") ?? _reason;
            _reason = StringProperty(root, "permissionDecisionReason", "permission_decision_reason") ?? _reason;
            _additionalContext = StringProperty(root, "additionalContext", "additional_context") ?? _additionalContext;
            if (ObjectProperty(root, "updatedInput", "updated_input") is { } updatedInput)
            {
                _updatedInput = updatedInput.Clone();
            }
        }

        private void ReadHookSpecific(JsonElement specific, string eventName)
        {
            if (StringProperty(specific, "permissionDecision", "permission_decision", "decision") is { } decision)
            {
                ApplyPermissionDecision(decision);
            }

            _reason = StringProperty(specific, "permissionDecisionReason", "permission_decision_reason", "reason") ?? _reason;

            // A hookSpecificOutput addressed to a different event must not leak its additionalContext into this one;
            // its decision/reason/updatedInput still apply.
            if (IsAddressedTo(specific, eventName))
            {
                _additionalContext = StringProperty(specific, "additionalContext", "additional_context") ?? _additionalContext;
            }

            if (ObjectProperty(specific, "updatedInput", "updated_input") is { } updatedInput)
            {
                _updatedInput = updatedInput.Clone();
            }
        }

        /// <summary><c>defer</c> clears the decision, a known decision replaces it, and anything else leaves it as it is.</summary>
        private void ApplyPermissionDecision(string permissionDecision)
        {
            var normalized = permissionDecision.Trim().ToLowerInvariant();
            if (normalized == "defer")
            {
                _decision = null;
            }
            else if (ParseDecisionString(normalized) is { } parsed)
            {
                _decision = parsed;
            }
        }

        /// <summary>
        ///     Whether a hookSpecificOutput is addressed to <paramref name="eventName" />: it names no event, or names it
        ///     as a string that, trimmed, equals the event name ignoring case.
        /// </summary>
        private static bool IsAddressedTo(JsonElement specific, string eventName)
        {
            if (FirstProperty(specific, "hookEventName", "hook_event_name") is not { } target)
            {
                return true;
            }

            return target.ValueKind == JsonValueKind.String &&
                   string.Equals(target.GetString()?.Trim(), eventName, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>A matcher's regex; null when its text is not a valid pattern (an entry's matcher never changes).</summary>
    private sealed class CompiledMatcher
    {
        public CompiledMatcher(string text)
        {
            try
            {
                Pattern = new Regex($"^({text})$", _MatcherOptions, _matcherTimeout);
            }
            catch
            {
                Pattern = null;
            }
        }

        public Regex? Pattern { get; }
    }

    /// <summary>The fields of one hook run's <c>hook</c> event.</summary>
    private sealed record HookRunFields(string Event, string? Command, long DurationMs, string Outcome, int? ExitCode, string? Reason, string? Stderr)
        : IDiagnosticFields
    {
        public JsonObject ToJsonObject()
        {
            return new JsonObject
            {
                ["event"] = Event,
                ["command"] = Command,
                ["durationMs"] = DurationMs,
                ["outcome"] = Outcome,
                ["exitCode"] = ExitCode,
                ["reason"] = Reason,
                ["stderr"] = Stderr
            };
        }
    }
}
