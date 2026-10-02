using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CodeNinja.Config;

namespace CodeNinja.Hooks;

/// <summary>
/// Central runner executing hook commands in parallel, streaming stdin JSON,
/// enforcing timeouts, terminating process trees, parsing stdout/stderr, and recording diagnostics.
/// </summary>
public class HookRunner
{
    private readonly HookSettings _settings;
    private readonly IHookProcessExecutor _executor;
    private readonly IHookDiagnostics? _diagnostics;
    private readonly JevAskBrake? _askBrake;

    /// <param name="askBrake">
    /// The optional one-way brake (FR7, AD-8): consulted only when a PreToolUse merge asks and <c>hooks.askDefault</c>
    /// resolved it to allow; it can only turn that allow into a deny.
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
    /// Gets the configured matcher entries for a given event name (case-insensitive).
    /// </summary>
    public IReadOnlyList<HookMatcherEntry>? GetMatchersForEvent(string? eventName)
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
    /// Resolves all matching hook commands for an event and optional tool/source name in config precedence order.
    /// Configured matchers are ignored for UserPromptSubmit and Stop events, which always match.
    /// </summary>
    public IReadOnlyList<HookCommandEntry> ResolveMatchingHooks(string eventName, string? target)
    {
        var matchers = GetMatchersForEvent(eventName);
        if (matchers == null || matchers.Count == 0)
        {
            return Array.Empty<HookCommandEntry>();
        }

        bool ignoreMatcher = string.Equals(eventName, "userpromptsubmit", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(eventName, "stop", StringComparison.OrdinalIgnoreCase);

        var matchingCommands = new List<HookCommandEntry>();
        foreach (var entry in matchers)
        {
            if (ignoreMatcher || IsMatcherMatch(entry.Matcher, target))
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

    private static bool IsMatcherMatch(string? matcher, string? target)
    {
        if (string.IsNullOrWhiteSpace(matcher) || matcher == "*")
        {
            return true;
        }

        if (target is null)
        {
            return false;
        }

        try
        {
            return Regex.IsMatch(target, $"^({matcher})$", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        }
        catch
        {
            return string.Equals(target, matcher, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Formats the JSON string streamed on stdin to the hook subprocess.
    /// </summary>
    public static string FormatStdin(string eventName, HookContext context)
    {
        var payload = new HookStdinPayload(
            SessionId: context.SessionId,
            TranscriptPath: context.TranscriptPath,
            Cwd: context.Cwd,
            PermissionMode: context.EffectivePermissionMode,
            HookEventName: eventName,
            ToolName: context.ToolName,
            ToolInput: SafeConvertObject(context.ToolInput),
            ToolResponse: SafeConvertObject(context.ToolResponse),
            Prompt: context.Prompt,
            Source: context.Source,
            StopHookActive: context.StopHookActive,
            AgentId: context.AgentId,
            AgentTranscriptPath: context.AgentTranscriptPath,
            AgentType: context.AgentType
        );

        try
        {
            var node = JsonSerializer.SerializeToNode(payload) as JsonObject ?? new JsonObject();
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
                SessionId: context.SessionId,
                TranscriptPath: context.TranscriptPath,
                Cwd: context.Cwd,
                PermissionMode: context.EffectivePermissionMode,
                HookEventName: eventName,
                ToolName: context.ToolName,
                Prompt: context.Prompt,
                Source: context.Source,
                StopHookActive: context.StopHookActive,
                AgentId: context.AgentId,
                AgentTranscriptPath: context.AgentTranscriptPath,
                AgentType: context.AgentType
            );
            return JsonSerializer.Serialize(safePayload);
        }
    }

    private static JsonNode? SafeConvertNode(object? obj)
    {
        if (obj == null) return null;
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
        if (obj == null) return null;

        if (obj is string s)
        {
            string trimmed = s.Trim();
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
    /// Executes all matching hooks for the specified event in parallel, streams formatted stdin JSON,
    /// enforces timeouts, maps process exit codes and output, emits diagnostic events, and merges decisions.
    /// </summary>
    public async Task<MergedHookResult> RunHooksAsync(
        string eventName,
        HookContext context,
        CancellationToken cancellationToken = default)
    {
        string? target = eventName.ToLowerInvariant() switch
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

        string stdinJson = FormatStdin(eventName, context);

        var tasks = matchingHooks.Select(hook => RunSingleHookAsync(hook, eventName, stdinJson, context, cancellationToken));
        var results = await Task.WhenAll(tasks);

        var merged = MergeResults(results);
        return await ApplyAskBrakeAsync(eventName, context, results, merged, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The one-way ask brake: for a PreToolUse merge whose raw decision is <c>ask</c> and whose effective decision
    /// resolved to allow, a confident "risky" from Jev turns the result into a deny. Every other outcome, and every other
    /// merge, is returned unchanged; nothing here can turn a deny into an allow.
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
                cancellationToken).ConfigureAwait(false);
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

    /// <summary>The first non-blank reason among the <c>ask</c> results, in config order (as <see cref="MergeResults"/> picks it).</summary>
    private static string? FirstAskReason(IReadOnlyList<HookResult> results) =>
        results.FirstOrDefault(r => r.Decision == HookDecision.Ask && !string.IsNullOrWhiteSpace(r.Reason))?.Reason;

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
            var result = new HookResult(
                Command: hook.Command ?? string.Empty,
                ExitCode: -1,
                Decision: null,
                Reason: ex.Message,
                AdditionalContext: null,
                UpdatedInput: null,
                IsError: true,
                TimedOut: false,
                Outcome: "error",
                Duration: TimeSpan.Zero,
                Stderr: ex.Message,
                Stdout: string.Empty
            );
            LogDiagnostic(eventName, hook, result, null);
            return result;
        }
    }

    private static HookResult ParseHookOutput(
        HookCommandEntry hook,
        string eventName,
        HookProcessOutput output)
    {
        string command = hook.Command ?? string.Empty;

        // 1. Timeout -> non-blocking error, tree killed
        if (output.TimedOut)
        {
            return new HookResult(
                Command: command,
                ExitCode: output.ExitCode,
                Decision: null,
                Reason: output.Stderr,
                AdditionalContext: null,
                UpdatedInput: null,
                IsError: true,
                TimedOut: true,
                Outcome: "timeout",
                Duration: output.Duration,
                Stderr: output.Stderr,
                Stdout: output.Stdout
            );
        }

        // 2. Exit Code 2 -> Block decision (deny) with stderr as reason
        if (output.ExitCode == 2)
        {
            string reason = !string.IsNullOrWhiteSpace(output.Stderr)
                ? output.Stderr.Trim()
                : "Hook execution blocked";

            return new HookResult(
                Command: command,
                ExitCode: output.ExitCode,
                Decision: HookDecision.Deny,
                Reason: reason,
                AdditionalContext: null,
                UpdatedInput: null,
                IsError: false,
                TimedOut: false,
                Outcome: "blocked",
                Duration: output.Duration,
                Stderr: output.Stderr,
                Stdout: output.Stdout
            );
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
                        string permStr = topPermDec.GetString()?.Trim().ToLowerInvariant() ?? "";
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
                            string decStr = hsoDec.GetString()?.Trim().ToLowerInvariant() ?? "";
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
                        bool hsoEventMatches = true;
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

                    string outcome = decision switch
                    {
                        HookDecision.Deny => "blocked",
                        HookDecision.Ask => "ask",
                        HookDecision.Allow => "allow",
                        _ => "success"
                    };

                    return new HookResult(
                        Command: command,
                        ExitCode: output.ExitCode,
                        Decision: decision,
                        Reason: reason,
                        AdditionalContext: additionalContext,
                        UpdatedInput: updatedInput,
                        IsError: false,
                        TimedOut: false,
                        Outcome: outcome,
                        Duration: output.Duration,
                        Stderr: output.Stderr,
                        Stdout: output.Stdout
                    );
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

                    return new HookResult(
                        Command: command,
                        ExitCode: output.ExitCode,
                        Decision: null,
                        Reason: null,
                        AdditionalContext: additionalContext,
                        UpdatedInput: null,
                        IsError: false,
                        TimedOut: false,
                        Outcome: "success",
                        Duration: output.Duration,
                        Stderr: output.Stderr,
                        Stdout: output.Stdout
                    );
                }
            }
        }

        // 4. Any other non-zero exit code -> Non-blocking error
        string errReason = !string.IsNullOrWhiteSpace(output.Stderr)
            ? output.Stderr.Trim()
            : $"Hook exited with code {output.ExitCode}";

        return new HookResult(
            Command: command,
            ExitCode: output.ExitCode,
            Decision: null,
            Reason: errReason,
            AdditionalContext: null,
            UpdatedInput: null,
            IsError: true,
            TimedOut: false,
            Outcome: "error",
            Duration: output.Duration,
            Stderr: output.Stderr,
            Stdout: output.Stdout
        );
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
        if (results.Count == 0) return MergedHookResult.Empty;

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

        string? blockReason = rawDecision == HookDecision.Deny ? denyReason : askReason;

        // 2. Resolve Ask to askDefault (default allow)
        HookDecision effectiveDecision;
        string? effectiveReason = blockReason;

        if (rawDecision == HookDecision.Deny)
        {
            effectiveDecision = HookDecision.Deny;
        }
        else if (rawDecision == HookDecision.Ask)
        {
            string askDefault = _settings.AskDefault ?? "allow";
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
        string? mergedContext = contexts.Count > 0 ? string.Join("\n", contexts) : null;

        // 4. UpdatedInput: detect conflict
        JsonElement? updatedInput = null;
        bool hasConflict = false;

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
                    if (!JsonElementsEqual(updatedInput.Value, r.UpdatedInput.Value))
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
            RawDecision: rawDecision,
            EffectiveDecision: effectiveDecision,
            Reason: effectiveReason,
            AdditionalContext: mergedContext,
            UpdatedInput: updatedInput,
            HasInputConflict: hasConflict,
            Results: results
        );
    }

    private static HookDecision? ParseDecisionString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string decStr = value.Trim().ToLowerInvariant();
        return decStr switch
        {
            "deny" or "block" => HookDecision.Deny,
            "allow" or "approve" => HookDecision.Allow,
            "ask" => HookDecision.Ask,
            _ => null
        };
    }

    private static bool JsonElementsEqual(JsonElement a, JsonElement b)
    {
        try
        {
            var nodeA = JsonNode.Parse(a.GetRawText());
            var nodeB = JsonNode.Parse(b.GetRawText());
            return JsonNode.DeepEquals(nodeA, nodeB);
        }
        catch
        {
            return a.GetRawText() == b.GetRawText();
        }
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
}
