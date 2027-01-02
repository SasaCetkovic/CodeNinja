using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Hooks;

public class HookRunner
{
    private const RegexOptions _MatcherOptions = RegexOptions.IgnoreCase | RegexOptions.Singleline;

    private static readonly TimeSpan _matcherTimeout = TimeSpan.FromSeconds(1);

    // An entry's matcher never changes, so even invalid patterns can be cached by entry.
    private static readonly ConditionalWeakTable<HookMatcherEntry, CompiledMatcher> _matchers = new();

    private readonly IAskBrake? _askBrake;
    private readonly IHookProcessExecutor _executor;
    private readonly ILogger<HookRunner> _logger;
    private readonly HookSettings _settings;

    public HookRunner(HookSettings? settings, IHookProcessExecutor executor, ILogger<HookRunner> logger, IAskBrake? askBrake = null)
    {
        _settings = settings ?? new HookSettings();
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _askBrake = askBrake;
    }

    public HookRunner(Settings settings, IHookProcessExecutor executor, ILogger<HookRunner> logger, IAskBrake? askBrake = null)
        : this(settings?.Hooks, executor, logger, askBrake)
    {
    }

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

    // A custom runner can override dispatch. Never substitute a receipt for its final tool output.
    internal bool MayRunPostToolUse(string tool) => GetType() != typeof(HookRunner) || ResolveMatchingHooks("PostToolUse", tool).Count != 0;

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
            // A regex timeout shouldn't prevent a literal match.
        }

        return string.Equals(target, matcher, StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatStdin(string eventName, HookContext context)
    {
        var payload = new HookStdinPayload(
            context.SessionId,
            context.TranscriptPath,
            context.Cwd,
            context.EffectivePermissionMode,
            eventName,
            context.ToolName,
            context.ToolInput,
            ParsedJsonOrText(context.ToolResponse),
            context.Prompt,
            context.Source,
            context.StopHookActive,
            context.AgentId,
            context.AgentTranscriptPath,
            context.AgentType);

        return JsonSerializer.Serialize(payload, HookJsonContext.Default.HookStdinPayload);
    }

    private static JsonElement? ParsedJsonOrText(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var trimmed = text.Trim();
        if ((trimmed.StartsWith('{') && trimmed.EndsWith('}')) ||
            (trimmed.StartsWith('[') && trimmed.EndsWith(']')))
        {
            try
            {
                return JsonElement.Parse(trimmed);
            }
            catch (JsonException)
            {
                return JsonValues.FromString(text);
            }
        }

        return JsonValues.FromString(text);
    }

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

    // The brake may veto an automatic approval, never override an explicit decision.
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
            var toolInput = merged.UpdatedInput ?? context.ToolInput;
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
            LogDiagnostic(eventName, hook, result, context.ToolName);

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

            LogDiagnostic(eventName, hook, result, context.ToolName);

            return result;
        }
    }

    private static HookResult ParseHookOutput(HookCommandEntry hook, string eventName, HookProcessOutput output)
    {
        var command = hook.Command ?? string.Empty;

        if (output.TimedOut)
        {
            return HookResult.Failed(command, output, output.Stderr);
        }

        // The hook protocol reserves exit code 2 for an explicit veto.
        if (output.ExitCode == 2)
        {
            var reason = !string.IsNullOrWhiteSpace(output.Stderr)
                ? output.Stderr.Trim()
                : "Hook execution blocked";

            return HookResult.Completed(command, output, "blocked", HookDecision.Deny, reason);
        }

        if (output.ExitCode == 0)
        {
            return ParseSuccessOutput(command, eventName, output);
        }

        var errorReason = !string.IsNullOrWhiteSpace(output.Stderr)
            ? output.Stderr.Trim()
            : $"Hook exited with code {output.ExitCode}";

        return HookResult.Failed(command, output, errorReason);
    }

    private static HookResult ParseSuccessOutput(string command, string eventName, HookProcessOutput output)
    {
        using var document = ParseJsonOrNull(output.Stdout);
        if (document != null && document.RootElement.ValueKind == JsonValueKind.Object)
        {
            return HookJsonOutput.Read(document.RootElement, eventName).ToResult(command, output);
        }

        return PlainTextResult(command, eventName, output);
    }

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

    private void LogDiagnostic(string eventName, HookCommandEntry hook, HookResult result, string? tool)
    {
        _logger.HookRan(new HookRunFields(eventName, hook.Command, (long)result.Duration.TotalMilliseconds, result.Outcome, result.ExitCode,
            result.Reason, result.Stderr, tool));
    }

    private MergedHookResult MergeResults(IReadOnlyList<HookResult> results)
    {
        if (results.Count == 0)
        {
            return MergedHookResult.Empty;
        }

        var raw = TallyDecisions(results);

        var effective = ResolveAsk(raw);

        var contexts = results
            .Where(r => !string.IsNullOrWhiteSpace(r.AdditionalContext))
            .Select(r => r.AdditionalContext!.Trim())
            .ToList();

        var mergedContext = contexts.Count > 0 ? string.Join("\n", contexts) : null;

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

    private static string? StringProperty(JsonElement element, params ReadOnlySpan<string> names)
    {
        return FirstProperty(element, names) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }

    private static JsonElement? ObjectProperty(JsonElement element, params ReadOnlySpan<string> names)
    {
        return FirstProperty(element, names) is { ValueKind: JsonValueKind.Object } value ? value : null;
    }

    private readonly record struct RawVerdict(HookDecision? Decision, string? Reason);

    private readonly record struct EffectiveVerdict(HookDecision Decision, string? Reason);

    // Missing or mistyped hook-specific fields must not erase top-level values.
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
