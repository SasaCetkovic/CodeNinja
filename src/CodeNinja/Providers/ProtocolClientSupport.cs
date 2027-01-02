using System.Buffers;
using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

internal static class ProtocolClientSupport
{
    public const string OriginKey = "cn.origin";
    public const string RuntimeUsageKey = "cn.runtimeUsage";

    private const string _DefaultProtocol = Profile.ChatCompletionsProtocol;

    private const string _ChatGptProvider = "chatgpt";

    private const string _AnthropicProvider = "anthropic";

    private const string _ModelDigestPrefix = "cn-model-v1:";

    public const int MaxErrorBodyChars = 1000;

    private static readonly FrozenSet<string> _affinitySpellings =
        new[] { "sessionAffinity", "session-affinity", "session_affinity", "x-session-affinity" }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly SearchValues<char> _idChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-");

    // Order matters when an endpoint contains more than one fragment: the first match wins.
    private static readonly KeyValuePair<string, string>[] _providerFragments =
    [
        new("bigmodel.cn", "zhipu"),
        new("zhipu", "zhipu"),
        new("deepseek.com", "deepseek"),
        new("moonshot.cn", "moonshot"),
        new("kimi", "moonshot"),
        new("fireworks.ai", "fireworks"),
        new("openrouter.ai", "openrouter"),
        new("openai.com", "openai")
    ];

    public static string ProtocolOf(Profile profile)
    {
        return string.IsNullOrWhiteSpace(profile.Protocol) ? _DefaultProtocol : profile.Protocol;
    }

    public static bool IsResponses(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return string.Equals(profile.Protocol, Profile.ResponsesProtocol, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAnthropic(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return string.Equals(profile.Protocol, Profile.AnthropicProtocol, StringComparison.OrdinalIgnoreCase);
    }

    // ANTHROPIC_BASE_URL must not redirect requests for other protocols or explicit endpoints.
    public static string? EffectiveEndpoint(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var endpoint = profile.Endpoint;
        if (!string.IsNullOrWhiteSpace(endpoint) || !IsAnthropic(profile))
        {
            return endpoint;
        }

        var baseUrl = Environment.GetEnvironmentVariable(AnthropicMessagesClient.BaseUrlVariable);

        return string.IsNullOrWhiteSpace(baseUrl) ? AnthropicMessagesClient.DefaultEndpoint : baseUrl.Trim();
    }

    public static Uri RequestUri(string endpoint, string resource)
    {
        var uri = new Uri(endpoint.Trim(), UriKind.RelativeOrAbsolute);
        if (uri.IsAbsoluteUri)
        {
            return new UriBuilder(uri) { Path = NormalizePath(uri.AbsolutePath, resource) }.Uri;
        }

        // A relative endpoint is resolved against HttpClient.BaseAddress when the request is sent.
        return new Uri(NormalizePath(uri.OriginalString, resource), UriKind.Relative);
    }

    private static string NormalizePath(string address, string? resource = null)
    {
        var end = address.AsSpan().IndexOfAny('?', '#');
        if (end < 0)
        {
            end = address.Length;
        }

        var path = address.AsSpan(0, end).TrimEnd('/');
        if (resource != null && (path.EndsWith(resource, StringComparison.OrdinalIgnoreCase) || path.Equals(resource.AsSpan(1), StringComparison.OrdinalIgnoreCase)))
        {
            resource = null;
        }

        return string.Concat(path, resource, address.AsSpan(end));
    }

    public static bool UsesChatGptSignIn(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return profile.Auth == ProviderDefinition.ChatGptAuth;
    }

    public static string OriginFor(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var provider = ResolveOriginProvider(profile, ResolveProvider(profile, null));

        return Origin(profile, provider, profile.Model ?? "default");
    }

    public static string Origin(Profile profile, string originProvider, string requestedModel)
    {
        var model = requestedModel;
        if (profile.Extras?.TryGetValue("model", out var extra) == true && extra.ValueKind == JsonValueKind.String)
        {
            // Body overrides win even over ChatOptions. Never persist an expanded extra in the transcript.
            model = ModelDigest(extra.GetString()!);
        }
        else if (model.StartsWith(_ModelDigestPrefix, StringComparison.OrdinalIgnoreCase) || model.Contains('|'))
        {
            // A literal model ID must not impersonate a digest or split the origin into extra fields.
            model = ModelDigest(model);
        }

        return $"{originProvider}|{model}|{ProtocolOf(profile)}";
    }

    private static string ModelDigest(string model)
    {
        return _ModelDigestPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(model.ToUpperInvariant())));
    }

    // Plain IDs include legacy origins and calls that name the same model without an override.
    public static bool SameModel(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var leftIsDigest = left.StartsWith(_ModelDigestPrefix, StringComparison.OrdinalIgnoreCase);
        var rightIsDigest = right.StartsWith(_ModelDigestPrefix, StringComparison.OrdinalIgnoreCase);

        if (leftIsDigest == rightIsDigest)
        {
            return false;
        }

        var digest = leftIsDigest ? left : right;
        var plain = leftIsDigest ? right : left;

        return string.Equals(digest, ModelDigest(plain), StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveOriginProvider(Profile profile, string provider)
    {
        var effective = EffectiveEndpoint(profile);
        if (provider != "custom" || string.IsNullOrWhiteSpace(effective))
        {
            return provider;
        }

        // Classification remains "custom"; reasoning provenance must distinguish its actual endpoint.
        var endpoint = NormalizePath(Uri.TryCreate(effective, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : effective.Trim());

        return "custom:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
    }

    public static string ResolveProvider(Profile profile, string? explicitProvider)
    {
        if (!string.IsNullOrWhiteSpace(explicitProvider))
        {
            return explicitProvider;
        }

        if (ExtrasProvider(profile) is { } named)
        {
            return named;
        }

        var endpoint = EffectiveEndpoint(profile)?.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            return ProviderOfEndpoint(endpoint) ?? "custom";
        }

        // No endpoint with the ChatGPT sign-in means the subscription endpoint.
        return UsesChatGptSignIn(profile) ? _ChatGptProvider : "custom";
    }

    private static string? ExtrasProvider(Profile profile)
    {
        if (profile.Extras == null || !profile.Extras.TryGetValue("provider", out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var name = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();

        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static string? ProviderOfEndpoint(string endpoint)
    {
        // A ChatGPT subscription endpoint can be configured independently of the sign-in method.
        if (IsOnChatGptHost(endpoint))
        {
            return _ChatGptProvider;
        }

        if (IsOnHost(endpoint, "api.anthropic.com"))
        {
            return _AnthropicProvider;
        }

        if (IsOnHost(endpoint, "api.mistral.ai"))
        {
            return "mistral";
        }

        foreach (var (fragment, provider) in _providerFragments)
        {
            if (endpoint.Contains(fragment))
            {
                return provider;
            }
        }

        return null;
    }

    private static bool IsOnChatGptHost(string endpoint)
    {
        return Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Host == "chatgpt.com" || uri.Host.EndsWith(".chatgpt.com", StringComparison.Ordinal));
    }

    private static bool IsOnHost(string endpoint, string host)
    {
        return Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) && uri.Host == host;
    }

    public static bool CanReplayReasoning(ChatMessage message, string origin, bool protectedData)
    {
        // An origin restored from a session file comes back as a JsonElement string.
        var stamped = message.AdditionalProperties?.GetValueOrDefault(OriginKey) switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
            _ => null
        };

        // Chat Completions also accepts untagged text, but protected reasoning requires the same provider.
        if (string.IsNullOrWhiteSpace(stamped))
        {
            return !protectedData;
        }

        if (string.Equals(stamped, origin, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var source = stamped.Split('|');
        var target = origin.Split('|');

        return source.Length == 3 && target.Length == 3 &&
               (!protectedData || string.Equals(source[0], target[0], StringComparison.OrdinalIgnoreCase)) &&
               string.Equals(source[2], target[2], StringComparison.OrdinalIgnoreCase) && SameModel(source[1], target[1]);
    }

    // Append by default to preserve Chat Completions' handling of duplicate headers.
    public static void ApplyHeaderExtras(HttpRequestMessage request, Profile profile, bool replace = false)
    {
        if (profile.Extras == null)
        {
            return;
        }

        foreach (var (key, value) in profile.Extras)
        {
            if (value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                ApplyHeaderExtra(request.Headers, key, value, replace);
            }
        }
    }

    private static void ApplyHeaderExtra(HttpRequestHeaders headers, string key, JsonElement value, bool replace)
    {
        if (_affinitySpellings.Contains(key))
        {
            var affinity = HeaderText(value);
            SetHeader(headers, "session-affinity", affinity, replace);
            SetHeader(headers, "x-session-affinity", affinity, replace);
        }
        else if (key.StartsWith("header:", StringComparison.OrdinalIgnoreCase))
        {
            SetHeader(headers, key["header:".Length..], HeaderText(value), replace);
        }
        else if (key.StartsWith("x-", StringComparison.OrdinalIgnoreCase))
        {
            SetHeader(headers, key, HeaderText(value), replace);
        }
        else if (string.Equals(key, "headers", StringComparison.OrdinalIgnoreCase))
        {
            ApplyHeadersObject(headers, value, replace);
        }
    }

    private static string HeaderText(JsonElement value)
    {
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
    }

    private static void ApplyHeadersObject(HttpRequestHeaders headers, JsonElement value, bool replace)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in value.EnumerateObject())
        {
            if (property.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                SetHeader(headers, property.Name, HeaderText(property.Value), replace);
            }
        }
    }

    private static void SetHeader(HttpRequestHeaders headers, string name, string? value, bool replace)
    {
        if (replace)
        {
            headers.Remove(name);
        }

        headers.TryAddWithoutValidation(name, value);
    }

    // A body extra can replace the entire field carrying the requested system prompt.
    public static string? SystemPromptConflict(Profile profile)
    {
        var field = IsResponses(profile) ? "instructions" : IsAnthropic(profile) ? "system" : "messages";
        return BodyExtras(profile).Any(extra => extra.Key == field) ? $"--system-prompt conflicts with extras.{field}." : null;
    }

    public static IEnumerable<KeyValuePair<string, JsonElement>> BodyExtras(Profile profile)
    {
        if (profile.Extras == null)
        {
            yield break;
        }

        foreach (var (key, value) in profile.Extras)
        {
            if (value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) && !IsHeaderExtra(key) && !IsClientFlagExtra(key))
            {
                yield return new KeyValuePair<string, JsonElement>(key, value);
            }
        }
    }

    public static bool IsHeaderExtra(string key)
    {
        return _affinitySpellings.Contains(key)
               || key.StartsWith("x-", StringComparison.OrdinalIgnoreCase)
               || key.StartsWith("header:", StringComparison.OrdinalIgnoreCase)
               || string.Equals(key, "headers", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsClientFlagExtra(string key)
    {
        return string.Equals(key, ChatCompletionsClient.StreamUsageExtra, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTransientStatusCode(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;

        return code == 429 || (code >= 500 && code <= 504);
    }

    private static TimeSpan GetBackoff(TimeSpan initialBackoff, int attempt, RetryConditionHeaderValue? retryAfter = null, TimeProvider? time = null)
    {
        if (retryAfter != null)
        {
            if (retryAfter.Delta.HasValue)
            {
                return retryAfter.Delta.Value;
            }

            if (retryAfter.Date.HasValue)
            {
                var delay = retryAfter.Date.Value - (time ?? TimeProvider.System).GetUtcNow();

                return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
            }
        }

        if (initialBackoff == TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var factor = Math.Pow(2, attempt - 1);

        return TimeSpan.FromMilliseconds(initialBackoff.TotalMilliseconds * factor);
    }

    /// <summary>Once the caller sees an event, retrying could duplicate output or tool calls.</summary>
    public static async Task<SseAttempt> OpenAsync(SseRequest request, CancellationToken cancellationToken)
    {
        var time = request.Time ?? TimeProvider.System;
        for (var attempt = 1;; attempt++)
        {
            var messageId = $"msg_{Guid.NewGuid():N}";

            // A ChatGptSignInException fails the turn with its own message; signing in is not something a retry fixes.
            var prepared = await request.PrepareRequest(cancellationToken);
            using (prepared.Request)
            {
                var canRetry = attempt <= request.MaxRetries;
                var sent = await SendAsync(request, prepared, canRetry, cancellationToken);
                if (sent.Response is { } response)
                {
                    var opened = new SseAttempt(response, messageId, prepared.Secret);
                    if (await TryReadFirstEventAsync(opened, request.IsTransientFirstEvent, canRetry, cancellationToken))
                    {
                        return opened;
                    }
                }

                await Task.Delay(GetBackoff(request.InitialBackoff, attempt, sent.RetryAfter, time), time, cancellationToken);
            }
        }
    }

    private static async Task<SendOutcome> SendAsync(SseRequest request, PreparedRequest prepared, bool canRetry, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await request.HttpClient.SendAsync(prepared.Request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException) when (canRetry)
        {
            return new SendOutcome(null, null);
        }

        if (request.IsTransient(response.StatusCode) && canRetry)
        {
            var retryAfter = response.Headers.RetryAfter;
            response.Dispose();

            return new SendOutcome(null, retryAfter);
        }

        // A "prompt is too long" rejection keeps its body, so ContextOverflow recognizes it.
        if (!response.IsSuccessStatusCode)
        {
            await ThrowForStatusAsync(response, cancellationToken, prepared.Secret, request);
        }

        return new SendOutcome(response, null);
    }

    private static async Task<bool> TryReadFirstEventAsync(SseAttempt opened, Func<SseEvent, bool>? isTransientFirstEvent, bool canRetry,
        CancellationToken cancellationToken)
    {
        try
        {
            await opened.ReadFirstEventAsync(cancellationToken);
            if (canRetry && opened.HasFirstEvent && isTransientFirstEvent is { } isTransient && isTransient(opened.Events.Current.Data))
            {
                opened.Events.Current.Data.Dispose();
                await opened.DisposeAsync();

                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && canRetry && !cancellationToken.IsCancellationRequested)
        {
            await opened.DisposeAsync();

            return false;
        }
        catch
        {
            await opened.DisposeAsync();

            throw;
        }
    }

    public static async Task<ChatResponse> CollectAsync(IAsyncEnumerable<ChatResponseUpdate> updates, string effectiveModelId, string origin)
    {
        var reasoning = new StringBuilder();
        var text = new StringBuilder();
        var toolCalls = new List<FunctionCallContent>();
        string? protectedReasoning = null;
        string? messageId = null;
        ChatFinishReason? finishReason = null;
        UsageDetails? usage = null;

        await foreach (var update in updates)
        {
            foreach (var content in update.Contents)
            {
                switch (content)
                {
                    case UsageContent uc:
                        // Usage belongs to the response, never to the assistant message (one per stream).
                        usage = uc.Details;

                        break;
                    case TextReasoningContent rc:
                        reasoning.Append(rc.Text);
                        protectedReasoning ??= rc.ProtectedData;

                        break;
                    case TextContent tc:
                        text.Append(tc.Text);

                        break;
                    case FunctionCallContent fcc:
                        toolCalls.Add(fcc);

                        break;
                }
            }

            messageId = update.MessageId ?? messageId;
            finishReason = update.FinishReason ?? finishReason;
        }

        var contents = new List<AIContent>();
        if (reasoning.Length > 0 || protectedReasoning != null)
        {
            contents.Add(new TextReasoningContent(reasoning.ToString()) { ProtectedData = protectedReasoning });
        }

        if (text.Length > 0)
        {
            contents.Add(new TextContent(text.ToString()));
        }

        contents.AddRange(toolCalls);

        var assistantMessage = new ChatMessage(ChatRole.Assistant, contents)
        {
            MessageId = messageId,
            AdditionalProperties = new AdditionalPropertiesDictionary { [OriginKey] = origin }
        };

        return new ChatResponse(assistantMessage)
        {
            ModelId = effectiveModelId,
            FinishReason = finishReason,
            Usage = usage,
            AdditionalProperties = new AdditionalPropertiesDictionary { [OriginKey] = origin }
        };
    }

    public static HttpContent JsonContent(byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        return content;
    }

    // Match ^[a-zA-Z0-9_-]+$ as .NET does: $ also matches before a final line feed.
    public static bool IsValidId(string id)
    {
        var span = id.AsSpan();
        if (span.EndsWith('\n'))
        {
            span = span[..^1];
        }

        return span.Length > 0 && !span.ContainsAnyExcept(_idChars);
    }

    public static string ReplaceInvalidIdChars(string id)
    {
        if (!id.AsSpan().ContainsAnyExcept(_idChars))
        {
            return id;
        }

        return string.Create(id.Length, id, static (chars, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                chars[i] = _idChars.Contains(source[i]) ? source[i] : '_';
            }
        });
    }

    // The status alone rarely identifies a rejected parameter. Redact the body before truncating it.
    private static async Task ThrowForStatusAsync(HttpResponseMessage response, CancellationToken cancellationToken, string? secret, SseRequest request)
    {
        using (response)
        {
            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                body = string.Empty;
            }

            body = Redact(body, secret);
            if ((int)response.StatusCode is 400 or 422 && request.Recovery?.FromHttp(body) is { } rejection)
            {
                throw new HttpRequestException($"Provider returned HTTP {(int)response.StatusCode}: {rejection.Message}", rejection, response.StatusCode);
            }

            var hint = request.FailureHint(response.StatusCode);
            if (body.Length > MaxErrorBodyChars)
            {
                body = body[..MaxErrorBodyChars];
            }

            var code = (int)response.StatusCode;
            var message = $"Provider returned HTTP {code} ({response.ReasonPhrase ?? response.StatusCode.ToString()})";
            if (!string.IsNullOrWhiteSpace(body))
            {
                message += ": " + body.Trim();
            }

            if (!string.IsNullOrEmpty(hint))
            {
                message += "; " + hint;
            }

            throw new HttpRequestException(message, null, response.StatusCode);
        }
    }

    public static string Redact(string text, string? secret)
    {
        return string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(text) ? text : text.Replace(secret, "[redacted]", StringComparison.Ordinal);
    }

    public static bool TryConvertBool(JsonElement value, out bool result)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            result = value.GetBoolean();

            return true;
        }

        if (value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out result))
        {
            return true;
        }

        result = false;

        return false;
    }

    public static string ExtractText(ChatMessage msg)
    {
        var textItems = msg.Contents.OfType<TextContent>().ToList();

        if (textItems.Count > 0)
        {
            return string.Join(string.Empty, textItems.Select(t => t.Text ?? string.Empty));
        }

        return msg.Text ?? string.Empty;
    }

    public static string ToolResultText(FunctionResultContent result)
    {
        return MeaiJson.ResultToString(result.Result);
    }

    public static string ArgumentsJson(FunctionCallContent call)
    {
        if (call.Arguments != null)
        {
            return MeaiJson.ArgumentsToJsonString(call.Arguments);
        }

        if (call.RawRepresentation is string rawArguments && !string.IsNullOrWhiteSpace(rawArguments))
        {
            return rawArguments;
        }

        return "{}";
    }

    private readonly record struct SendOutcome(HttpResponseMessage? Response, RetryConditionHeaderValue? RetryAfter);
}
