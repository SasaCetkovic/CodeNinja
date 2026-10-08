using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Skills;

/// <summary>Lazy activation against a frozen catalog. The transcript is the only durable loaded state.</summary>
public sealed class SkillActivation
{
    public const string Name = "Skill";
    public const string Schema = """{"type":"object","properties":{"name":{"type":"string","description":"Name from the available skills catalog."}},"required":["name"],"additionalProperties":false}""";
    private const string SuccessPrefix = "Skill activated: ";

    private static readonly UTF8Encoding Utf8 = new(false, true);

    // Output is model-facing text, not HTML: keep non-ASCII and markup characters readable.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly ConditionalWeakTable<FunctionCallContent, BatchState> _batches = new();
    private readonly Func<SkillCatalog> _catalog;
    private readonly Func<int> _maxResultChars;
    private readonly ConditionalWeakTable<FunctionCallContent, PendingCall> _pending = new();
    private readonly Action<string>? _warning;

    public SkillActivation(Func<SkillCatalog> catalog, Func<int>? maxResultChars = null, Action<string>? warning = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _maxResultChars = maxResultChars ?? (() => 0);
        _warning = warning;
    }

    /// <summary>Uses actual invocation history, which includes rounds not yet committed to the session.</summary>
    public async Task<string> ActivateAsync(string name, FunctionInvocationContext? context,
        IEnumerable<ChatMessage> history, CancellationToken cancellationToken = default)
    {
        IdentityState? identityState = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BatchKey(context) is { } key && context?.CallContent is { } call)
            {
                var batch = _batches.GetValue(key, _ => new BatchState());
                identityState = batch.Identities.GetOrAdd(name, _ => new IdentityState());
                await identityState.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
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
            }

            if (identityState?.Loaded == true || LoadedIdentities(history).Contains(name))
                return $"Skill already loaded: {JsonSerializer.Serialize(name, Json)}";

            var skill = _catalog().Entries.FirstOrDefault(entry => entry.Name == name);

            if (skill is null) return $"error: unknown skill {JsonSerializer.Serialize(name, Json)}";
            var text = await File.ReadAllTextAsync(skill.FilePath, Utf8, cancellationToken).ConfigureAwait(false);
            var body = Body(text);
            cancellationToken.ThrowIfCancellationRequested();
            var max = _maxResultChars();
            if (max > 0 && body.Length > max)

                // Diagnostic failures cannot turn a completed read into a failed activation.
                try
                {
                    _warning?.Invoke($"warning: skill '{name}' body has {body.Length} characters, exceeding tools.maxResultChars ({max}); returning the complete body");
                }
                catch
                {
                }

            return SuccessPrefix + JsonSerializer.Serialize(skill.Name, Json) + "\nBase directory: " +
                   JsonSerializer.Serialize(Path.GetDirectoryName(skill.FilePath), Json) + "\n\n" + body;
        }
        catch (OperationCanceledException)
        {
            return "error: cancelled";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or DecoderFallbackException)
        {
            return "error: cannot activate skill: " + ex.Message.ReplaceLineEndings(" ");
        }
    }

    /// <summary>Release same-batch waiters only after validation, hooks and cancellation have finished.</summary>
    public void Complete(FunctionInvocationContext context, object? result)
    {
        if (context.CallContent is not { } call) return;
        var pending = _pending.GetValue(call, _ => new PendingCall());
        lock (pending)
        {
            if (pending.Completed) return;
            pending.Completed = true;

            if (pending.State is not { } state) return;
            if (SuccessfulIdentity(ResultText(result)) == pending.Identity) state.Loaded = true;
            state.Gate.Release();
        }
    }

    public static HashSet<string> LoadedIdentities(IEnumerable<ChatMessage> messages)
    {
        var loaded = new HashSet<string>(StringComparer.Ordinal);
        var calls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        foreach (var content in message.Contents)
        {
            if (message.Role == ChatRole.Assistant && content is FunctionCallContent { Name: Name } call)
                calls.Add(call.CallId);

            if (message.Role == ChatRole.Tool && content is FunctionResultContent result &&
                result.Exception is null && calls.Contains(result.CallId) &&
                SuccessfulIdentity(ResultText(result.Result)) is { } identity)
                loaded.Add(identity);
        }

        return loaded;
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
        if (text is null || !text.StartsWith(SuccessPrefix, StringComparison.Ordinal)) return null;
        var end = text.IndexOf('\n');

        if (end < 0 || !text.AsSpan(end + 1).StartsWith("Base directory: ")) return null;

        // Decoding accepts both relaxed markers and legacy default-escaped markers from resumed transcripts.
        try
        {
            return JsonSerializer.Deserialize<string>(text[SuccessPrefix.Length..end]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Body(string text)
    {
        var position = 0;

        string? ReadLine()
        {
            if (position >= text.Length) return null;
            var end = text.IndexOf('\n', position);
            if (end < 0) end = text.Length;
            var line = text[position..end];
            position = end < text.Length ? end + 1 : end;

            return line.EndsWith('\r') ? line[..^1] : line;
        }

        if (ReadLine()?.TrimStart('\uFEFF') != "---") throw new FormatException("missing YAML frontmatter");
        string? line;
        while ((line = ReadLine()) is not null && line != "---")
        {
        }

        if (line is null) throw new FormatException("missing frontmatter closing delimiter");

        return text[position..];
    }

    private static FunctionCallContent? BatchKey(FunctionInvocationContext? context)
    {
        if (context?.Messages is not { } messages || context.CallContent is null) return null;
        var start = messages.Count;
        while (start > 0 && messages[start - 1].Role == ChatRole.Assistant) start--;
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