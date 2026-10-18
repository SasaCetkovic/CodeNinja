using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Skills;

/// <summary>Lazy activation against a frozen catalog. The transcript is the only durable loaded state.</summary>
public sealed class SkillActivation
{
    public const string Name = "Skill";
    public const string Schema = """{"type":"object","properties":{"name":{"type":"string","description":"Name from the available skills catalog."}},"required":["name"],"additionalProperties":false}""";
    private const string _SuccessPrefix = "Skill activated: ";

    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ConditionalWeakTable<FunctionCallContent, BatchState> _batches = new();
    private readonly Func<SkillCatalog> _catalog;
    private readonly ILogger<SkillActivation> _logger;
    private readonly Func<int> _maxResultChars;
    private readonly ConditionalWeakTable<FunctionCallContent, PendingCall> _pending = new();
    private readonly Action<string>? _print;

    /// <param name="logger">Where the body-size warning's <c>skill-warning</c> event goes.</param>
    /// <param name="print">Also shows the body-size warning, for the root session's terminal; never a log.</param>
    public SkillActivation(Func<SkillCatalog> catalog, ILogger<SkillActivation> logger, Func<int>? maxResultChars = null, Action<string>? print = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _maxResultChars = maxResultChars ?? (() => 0);
        _print = print;
    }

    /// <summary>Uses actual invocation history, which includes rounds not yet committed to the session.</summary>
    public async Task<string> ActivateAsync(string name, FunctionInvocationContext? context, IEnumerable<ChatMessage> history, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identityState = await EnterBatchGateAsync(name, context, cancellationToken);

            if (identityState?.Loaded == true || LoadedIdentities(history).Contains(name))
            {
                return $"Skill already loaded: {JsonText.Quote(name)}";
            }

            var skill = _catalog().Entries.FirstOrDefault(entry => entry.Name == name);

            if (skill is null)
            {
                return $"error: unknown skill {JsonText.Quote(name)}";
            }

            var text = await File.ReadAllTextAsync(skill.FilePath, _utf8, cancellationToken);
            var body = Body(text);
            cancellationToken.ThrowIfCancellationRequested();
            WarnIfOverLimit(name, body);

            return _SuccessPrefix + JsonText.Quote(skill.Name) + "\nBase directory: " +
                   JsonText.Quote(Path.GetDirectoryName(skill.FilePath)) + "\n\n" + body;
        }
        catch (OperationCanceledException)
        {
            return "error: canceled";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or DecoderFallbackException)
        {
            return "error: cannot activate skill: " + ex.Message.ReplaceLineEndings(" ");
        }
    }

    /// <summary>
    ///     Waits for this name's turn among the calls of the same batch and records the call's identity; null when the call
    ///     belongs to no batch. A call the invoker already completed releases the turn and is canceled.
    /// </summary>
    private async Task<IdentityState?> EnterBatchGateAsync(string name, FunctionInvocationContext? context, CancellationToken cancellationToken)
    {
        if (BatchKey(context) is not { } key || context?.CallContent is not { } call)
        {
            return null;
        }

        var batch = _batches.GetValue(key, _ => new BatchState());
        var identityState = batch.Identities.GetOrAdd(name, _ => new IdentityState());
        await identityState.Gate.WaitAsync(cancellationToken);
        var pending = _pending.GetValue(call, _ => new PendingCall());
        lock (pending)
        {
            // The invoker may finish a timed-out call before this read's continuation resumes.
            if (pending.Completed)
            {
                identityState.Gate.Release();

                throw new OperationCanceledException();
            }

            pending.Identity = name;
            pending.State = identityState;
        }

        return identityState;
    }

    /// <summary>Warns when the body exceeds <c>tools.maxResultChars</c>; the complete body is returned all the same.</summary>
    private void WarnIfOverLimit(string name, string body)
    {
        var max = _maxResultChars();
        if (max > 0 && body.Length > max)
        {
            try
            {
                var warning = $"warning: skill '{name}' body has {body.Length} characters, exceeding tools.maxResultChars ({max}); returning the complete body";
                _print?.Invoke(warning);
                _logger.SkillWarning(warning);
            }
            catch
            {
                // Diagnostic failures cannot turn a completed read into a failed activation.
            }
        }
    }

    /// <summary>Release same-batch waiters only after validation, hooks and cancellation have finished.</summary>
    public void Complete(FunctionInvocationContext context, object? result)
    {
        if (context.CallContent is not { } call)
        {
            return;
        }

        var pending = _pending.GetValue(call, _ => new PendingCall());
        lock (pending)
        {
            if (pending.Completed)
            {
                return;
            }

            pending.Completed = true;

            if (pending.State is not { } state)
            {
                return;
            }

            if (SuccessfulIdentity(ResultText(result)) == pending.Identity)
            {
                state.Loaded = true;
            }

            state.Gate.Release();
        }
    }

    private static HashSet<string> LoadedIdentities(IEnumerable<ChatMessage> messages)
    {
        var loaded = new HashSet<string>(StringComparer.Ordinal);
        var calls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                if (message.Role == ChatRole.Assistant && content is FunctionCallContent { Name: Name } call)
                {
                    calls.Add(call.CallId);
                }

                if (LoadedIdentity(message, content, calls) is { } identity)
                {
                    loaded.Add(identity);
                }
            }
        }

        return loaded;
    }

    /// <summary>The skill that a tool message's content reports loaded: a successful result of one of <paramref name="calls" />.</summary>
    private static string? LoadedIdentity(ChatMessage message, AIContent content, HashSet<string> calls)
    {
        return message.Role == ChatRole.Tool && content is FunctionResultContent result &&
               result.Exception is null && calls.Contains(result.CallId)
            ? SuccessfulIdentity(ResultText(result.Result))
            : null;
    }

    private static string? ResultText(object? result)
    {
        return result switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
            _ => null
        };
    }

    private static string? SuccessfulIdentity(string? text)
    {
        if (text is null || !text.StartsWith(_SuccessPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var end = text.IndexOf('\n');

        if (end < 0 || !text.AsSpan(end + 1).StartsWith("Base directory: "))
        {
            return null;
        }

        // Decoding accepts both relaxed markers and legacy default-escaped markers from resumed transcripts.
        try
        {
            return JsonSerializer.Deserialize(text[_SuccessPrefix.Length..end], CommonJsonContext.Default.String);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Body(string text)
    {
        var split = Frontmatter.Split(text);
        _ = SkillCatalog.HeaderOf(split);

        return text[(int)split.BodyStart..];
    }

    private static FunctionCallContent? BatchKey(FunctionInvocationContext? context)
    {
        if (context?.Messages is not { } messages || context.CallContent is null)
        {
            return null;
        }

        var start = messages.Count;
        while (start > 0 && messages[start - 1].Role == ChatRole.Assistant)
        {
            start--;
        }

        var calls = messages.Skip(start).SelectMany(message => message.Contents.OfType<FunctionCallContent>()).ToArray();

        return calls.Any(call => ReferenceEquals(call, context.CallContent)) ? calls.FirstOrDefault() : null;
    }

    private sealed class BatchState
    {
        public ConcurrentDictionary<string, IdentityState> Identities { get; } = new(StringComparer.Ordinal);
    }

    private sealed class IdentityState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public bool Loaded { get; set; }
    }

    private sealed class PendingCall
    {
        public bool Completed { get; set; }
        public string? Identity { get; set; }
        public IdentityState? State { get; set; }
    }
}
