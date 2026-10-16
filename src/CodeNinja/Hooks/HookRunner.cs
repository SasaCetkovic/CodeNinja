using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using CodeNinja.Config;

namespace CodeNinja.Hooks;

/// <summary>
///     Central runner executing hook commands in parallel, streaming stdin JSON,
///     enforcing timeouts, terminating process trees, parsing stdout/stderr, and recording diagnostics.
/// </summary>
public class HookRunner
{
    private const RegexOptions _MatcherOptions = RegexOptions.IgnoreCase | RegexOptions.Singleline;

    private static readonly TimeSpan _matcherTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     The stdin payload's options: source-generated metadata for <see cref="HookStdinPayload" />, and reflection for
    ///     the runtime types its <c>object?</c> members hold.
    /// </summary>
    private static readonly JsonSerializerOptions _stdinOptions = new()
    {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(HookJsonContext.Default, new DefaultJsonTypeInfoResolver())
    };

    /// <summary>Each configured matcher compiled once (A12); null when the pattern is not a valid regex.</summary>
    private static readonly ConditionalWeakTable<HookMatcherEntry, CompiledMatcher> _matchers = new();

    private readonly JevAskBrake? _askBrake;
    private readonly IHookDiagnostics? _diagnostics;
    private readonly IHookProcessExecutor _executor;
    private readonly HookSettings _settings;

    /// <param name="askBrake">
    ///     The optional one-way brake (FR7, AD-8): consulted only when a PreToolUse merge asks and <c>hooks.askDefault</c>
    ///     resolved it to allow; it can only turn that allow into a deny.
    /// </param>
    public HookRunner(
        HookSettings? settings,
        IHookProcessExecutor? executor = null,
        IHookDiagnostics? diagnostics = null,
        JevAskBrake? askBrake = null)
    {
        _settings = settings ?? new HookSettings();
        _executor = executor ?? new DefaultHookProcessExecutor();
        _diagnostics = diagnostics;
        _askBrake = askBrake;
    }

    public HookRunner(
        Settings settings,
        IHookProcessExecutor? executor = null,
        IHookDiagnostics? diagnostics = null,
        JevAskBrake? askBrake = null)
        : this(settings?.Hooks, executor, diagnostics, askBrake)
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

        var matchingCommands = new List<HookCommandEntry>();
        foreach (var entry in matchers)
        {
            if (ignoreMatcher || IsMatcherMatch(entry, target))
            {
                if (entry.Hooks != null)
                {
                    foreach (var hook in entry.Hooks)
                    {
                        if (!string.IsNullOrWhiteSpace(hook.Command))
                        {
                            matchingCommands.Add(hook);
                        }
                    }
                }
            }
        }

        return matchingCommands;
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
            context.AgentType
        );

        try
        {
            var node = JsonSerializer.SerializeToNode(payload, _stdinOptions) as JsonObject ?? new JsonObject();
            if (context.ExtraFields != null)
            {
                foreach (var (k, v) in context.ExtraFields)
                {
                    if (!node.ContainsKey(k))
                    {
                        node[k] = SafeConvertNode(v);
                    }
                }
            }

            return node.ToJsonString();
        }
        catch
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
                AgentType: context.AgentType
            );

            return JsonSerializer.Serialize(safePayload, _stdinOptions);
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
            return JsonSerializer.SerializeToNode(obj);
        }
        catch
        {
            return JsonValue.Create(obj.ToString());
        }
    }

    private static object? SafeConvertObject(object? obj)
    {
        if (obj == null)
        {
            return null;
        }

        if (obj is string s)
        {
            var trimmed = s.Trim();
            if ((trimmed.StartsWith("{") && trimmed.EndsWith("}")) ||
                (trimmed.StartsWith("[") && trimmed.EndsWith("]")))
            {
                try
                {
                    return JsonSerializer.Deserialize<JsonElement>(trimmed);
                }
                catch
                {
                    return s;
                }
            }

            return s;
        }

        if (obj is JsonElement or JsonNode)
        {
            return obj;
        }

        try
        {
            return JsonSerializer.SerializeToNode(obj);
        }
        catch
        {
            return obj.ToString();
        }
    }

    /// <summary>
    ///     Executes all matching hooks for the specified event in parallel, streams formatted stdin JSON,
    ///     enforces timeouts, maps process exit codes and output, emits diagnostic events, and merges decisions.
    /// </summary>
    public async Task<MergedHookResult> RunHooksAsync(
        string eventName,
        HookContext context,
        CancellationToken cancellationToken = default)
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
            denyReason = await _askBrake.DenyReasonAsync(

                // Judge the input that would actually run: a hook's updatedInput replaces the original arguments.
                new AskBrakeInput(context.ToolName, FirstAskReason(results),
                    merged.UpdatedInput.HasValue ? merged.UpdatedInput.Value : context.ToolInput),
                cancellationToken);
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

    /// <summary>The first non-blank reason among the <c>ask</c> results, in config order (as <see cref="MergeResults" /> picks it).</summary>
    private static string? FirstAskReason(IReadOnlyList<HookResult> results)
    {
        return results.FirstOrDefault(r => r.Decision == HookDecision.Ask && !string.IsNullOrWhiteSpace(r.Reason))?.Reason;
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
            var result = HookResult.Failed(hook.Command ?? string.Empty,
                new HookProcessOutput(-1, string.Empty, ex.Message, false, TimeSpan.Zero), ex.Message);

            LogDiagnostic(eventName, hook, result, null);

            return result;
        }
    }

    private static HookResult ParseHookOutput(
        HookCommandEntry hook,
        string eventName,
        HookProcessOutput output)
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
            JsonDocument? doc = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(output.Stdout))
                {
                    doc = JsonDocument.Parse(output.Stdout);
                }
            }
            catch
            {
                doc = null;
            }

            using (doc)
            {
                if (doc != null && doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = doc.RootElement;
                    HookDecision? decision = null;
                    string? reason = null;
                    string? additionalContext = null;
                    JsonElement? updatedInput = null;

                    if (TryGetPropertyCaseInsensitive(root, "decision", out var decProp) &&
                        decProp.ValueKind == JsonValueKind.String)
                    {
                        decision = ParseDecisionString(decProp.GetString());
                    }

                    if ((TryGetPropertyCaseInsensitive(root, "permissionDecision", out var topPermDec) ||
                         TryGetPropertyCaseInsensitive(root, "permission_decision", out topPermDec)) &&
                        topPermDec.ValueKind == JsonValueKind.String)
                    {
                        var permStr = topPermDec.GetString()?.Trim().ToLowerInvariant() ?? "";
                        if (permStr == "defer")
                        {
                            decision = null;
                        }
                        else
                        {
                            var parsed = ParseDecisionString(permStr);
                            if (parsed != null)
                            {
                                decision = parsed;
                            }
                        }
                    }

                    if (TryGetPropertyCaseInsensitive(root, "reason", out var reasonProp) &&
                        reasonProp.ValueKind == JsonValueKind.String)
                    {
                        reason = reasonProp.GetString();
                    }

                    if ((TryGetPropertyCaseInsensitive(root, "permissionDecisionReason", out var topPermReason) ||
                         TryGetPropertyCaseInsensitive(root, "permission_decision_reason", out topPermReason)) &&
                        topPermReason.ValueKind == JsonValueKind.String)
                    {
                        reason = topPermReason.GetString();
                    }

                    if ((TryGetPropertyCaseInsensitive(root, "additionalContext", out var ctxProp) ||
                         TryGetPropertyCaseInsensitive(root, "additional_context", out ctxProp)) &&
                        ctxProp.ValueKind == JsonValueKind.String)
                    {
                        additionalContext = ctxProp.GetString();
                    }

                    if ((TryGetPropertyCaseInsensitive(root, "updatedInput", out var inputProp) ||
                         TryGetPropertyCaseInsensitive(root, "updated_input", out inputProp)) &&
                        inputProp.ValueKind == JsonValueKind.Object)
                    {
                        updatedInput = inputProp.Clone();
                    }

                    if ((TryGetPropertyCaseInsensitive(root, "hookSpecificOutput", out var hsoProp) ||
                         TryGetPropertyCaseInsensitive(root, "hook_specific_output", out hsoProp)) &&
                        hsoProp.ValueKind == JsonValueKind.Object)
                    {
                        if ((TryGetPropertyCaseInsensitive(hsoProp, "permissionDecision", out var hsoDec) ||
                             TryGetPropertyCaseInsensitive(hsoProp, "permission_decision", out hsoDec) ||
                             TryGetPropertyCaseInsensitive(hsoProp, "decision", out hsoDec)) &&
                            hsoDec.ValueKind == JsonValueKind.String)
                        {
                            var decStr = hsoDec.GetString()?.Trim().ToLowerInvariant() ?? "";
                            if (decStr == "defer")
                            {
                                decision = null;
                            }
                            else
                            {
                                var parsed = ParseDecisionString(decStr);
                                if (parsed != null)
                                {
                                    decision = parsed;
                                }
                            }
                        }

                        if ((TryGetPropertyCaseInsensitive(hsoProp, "permissionDecisionReason", out var hsoReason) ||
                             TryGetPropertyCaseInsensitive(hsoProp, "permission_decision_reason", out hsoReason) ||
                             TryGetPropertyCaseInsensitive(hsoProp, "reason", out hsoReason)) &&
                            hsoReason.ValueKind == JsonValueKind.String)
                        {
                            reason = hsoReason.GetString();
                        }

                        // DW-40: a hookSpecificOutput addressed to a different event must not leak its
                        // additionalContext into this one; its decision/reason/updatedInput still apply.
                        var hsoEventMatches = true;
                        if (TryGetPropertyCaseInsensitive(hsoProp, "hookEventName", out var hsoEvent) ||
                            TryGetPropertyCaseInsensitive(hsoProp, "hook_event_name", out hsoEvent))
                        {
                            hsoEventMatches = hsoEvent.ValueKind == JsonValueKind.String &&
                                              string.Equals(hsoEvent.GetString()?.Trim(), eventName, StringComparison.OrdinalIgnoreCase);
                        }

                        if (hsoEventMatches &&
                            (TryGetPropertyCaseInsensitive(hsoProp, "additionalContext", out var hsoCtx) ||
                             TryGetPropertyCaseInsensitive(hsoProp, "additional_context", out hsoCtx)) &&
                            hsoCtx.ValueKind == JsonValueKind.String)
                        {
                            additionalContext = hsoCtx.GetString();
                        }

                        if ((TryGetPropertyCaseInsensitive(hsoProp, "updatedInput", out var hsoInput) ||
                             TryGetPropertyCaseInsensitive(hsoProp, "updated_input", out hsoInput)) &&
                            hsoInput.ValueKind == JsonValueKind.Object)
                        {
                            updatedInput = hsoInput.Clone();
                        }
                    }

                    var outcome = decision switch
                    {
                        HookDecision.Deny => "blocked",
                        HookDecision.Ask => "ask",
                        HookDecision.Allow => "allow",
                        _ => "success"
                    };

                    return HookResult.Completed(command, output, outcome, decision, reason, additionalContext, updatedInput);
                }
                else
                {
                    // Fallback to plain-text additionalContext only for SessionStart and UserPromptSubmit
                    string? additionalContext = null;
                    if (string.Equals(eventName, "SessionStart", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(eventName, "UserPromptSubmit", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(output.Stdout))
                        {
                            additionalContext = output.Stdout.Trim();
                        }
                    }

                    // For other events (tools, stop), plain text stdout is ignored

                    return HookResult.Completed(command, output, "success", additionalContext: additionalContext);
                }
            }
        }

        // 4. Any other non-zero exit code -> Non-blocking error
        var errReason = !string.IsNullOrWhiteSpace(output.Stderr)
            ? output.Stderr.Trim()
            : $"Hook exited with code {output.ExitCode}";

        return HookResult.Failed(command, output, errReason);
    }

    private void LogDiagnostic(string eventName, HookCommandEntry hook, HookResult result, HookProcessOutput? output)
    {
        _diagnostics?.Write("hook", new
        {
            @event = eventName,
            command = hook.Command,
            durationMs = (long)result.Duration.TotalMilliseconds,
            outcome = result.Outcome,
            exitCode = result.ExitCode,
            reason = result.Reason,
            stderr = result.Stderr
        });
    }

    private MergedHookResult MergeResults(IReadOnlyList<HookResult> results)
    {
        if (results.Count == 0)
        {
            return MergedHookResult.Empty;
        }

        // 1. Decisions: deny beats ask, and ask beats allow
        HookDecision? rawDecision = null;
        string? denyReason = null;
        string? askReason = null;

        foreach (var r in results)
        {
            if (r.Decision == HookDecision.Deny)
            {
                rawDecision = HookDecision.Deny;
                if (string.IsNullOrWhiteSpace(denyReason) && !string.IsNullOrWhiteSpace(r.Reason))
                {
                    denyReason = r.Reason;
                }
            }
            else if (r.Decision == HookDecision.Ask)
            {
                if (rawDecision != HookDecision.Deny)
                {
                    rawDecision = HookDecision.Ask;
                }

                if (string.IsNullOrWhiteSpace(askReason) && !string.IsNullOrWhiteSpace(r.Reason))
                {
                    askReason = r.Reason;
                }
            }
            else if (r.Decision == HookDecision.Allow)
            {
                if (rawDecision == null)
                {
                    rawDecision = HookDecision.Allow;
                }
            }
        }

        var blockReason = rawDecision == HookDecision.Deny ? denyReason : askReason;

        // 2. Resolve Ask to askDefault (default allow)
        HookDecision effectiveDecision;
        var effectiveReason = blockReason;

        if (rawDecision == HookDecision.Deny)
        {
            effectiveDecision = HookDecision.Deny;
        }
        else if (rawDecision == HookDecision.Ask)
        {
            var askDefault = _settings.AskDefault ?? "allow";
            if (string.Equals(askDefault, "deny", StringComparison.OrdinalIgnoreCase))
            {
                effectiveDecision = HookDecision.Deny;
                effectiveReason ??= "Default ask action is deny";
            }
            else
            {
                effectiveDecision = HookDecision.Allow;
                effectiveReason = null;
            }
        }
        else
        {
            effectiveDecision = HookDecision.Allow;
            effectiveReason = null;
        }

        // 3. AdditionalContext: joined in config order
        var contexts = results
            .Where(r => !string.IsNullOrWhiteSpace(r.AdditionalContext))
            .Select(r => r.AdditionalContext!.Trim())
            .ToList();

        var mergedContext = contexts.Count > 0 ? string.Join("\n", contexts) : null;

        // 4. UpdatedInput: detect conflict
        JsonElement? updatedInput = null;
        var hasConflict = false;

        foreach (var r in results)
        {
            if (r.UpdatedInput.HasValue)
            {
                if (!updatedInput.HasValue)
                {
                    updatedInput = r.UpdatedInput.Value;
                }
                else
                {
                    if (!JsonElement.DeepEquals(updatedInput.Value, r.UpdatedInput.Value))
                    {
                        hasConflict = true;
                    }
                }
            }
        }

        if (hasConflict)
        {
            updatedInput = null;
        }

        return new MergedHookResult(
            rawDecision,
            effectiveDecision,
            effectiveReason,
            mergedContext,
            updatedInput,
            hasConflict,
            results
        );
    }

    private static HookDecision? ParseDecisionString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var decStr = value.Trim().ToLowerInvariant();

        return decStr switch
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
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;

                    return true;
                }
            }
        }

        value = default;

        return false;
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
}
