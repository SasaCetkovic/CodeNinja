using System.Buffers;
using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     What every protocol client shares: the origin an assistant message is stamped with and the check of that
///     stamp, provider resolution (with the effective endpoint of an <c>anthropic</c> profile), header and body extras
///     classification, the request that is retried only before its first SSE event, the non-success throw, the collected
///     response, and the string forms of tool results and call arguments. One copy, so <see cref="ChatCompletionsClient" />,
///     <see cref="ResponsesClient" /> and <see cref="AnthropicMessagesClient" /> cannot drift apart.
/// </summary>
internal static class ProtocolClientSupport
{
    /// <summary>The key of the origin stamp on updates and assistant messages.</summary>
    public const string OriginKey = "cn.origin";

    /// <summary>The protocol of a profile whose <c>protocol</c> is blank.</summary>
    private const string _DefaultProtocol = Profile.ChatCompletionsProtocol;

    /// <summary>The provider name of the ChatGPT subscription endpoint.</summary>
    private const string _ChatGptProvider = "chatgpt";

    /// <summary>The provider name of the Anthropic API host, <c>api.anthropic.com</c>.</summary>
    private const string _AnthropicProvider = "anthropic";

    /// <summary>An error response body is cut to this many characters in the exception message.</summary>
    public const int MaxErrorBodyChars = 1000;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = CommonJsonContext.Default
    };

    /// <summary>The extras keys that set the session-affinity headers, matched ignoring case.</summary>
    private static readonly FrozenSet<string> _affinitySpellings =
        new[] { "sessionAffinity", "session-affinity", "session_affinity", "x-session-affinity" }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The characters a wire id may hold where the API requires <c>^[a-zA-Z0-9_-]+$</c>.</summary>
    private static readonly SearchValues<char> _idChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-");

    /// <summary>
    ///     Endpoint fragments that name a provider, checked in this order against the lower-cased endpoint; the first one the
    ///     endpoint contains wins.
    /// </summary>
    private static readonly KeyValuePair<string, string>[] _providerFragments =
    [
        new("bigmodel.cn", "zhipu"),
        new("zhipu", "zhipu"),
        new("deepseek.com", "deepseek"),
        new("moonshot.cn", "moonshot"),
        new("kimi", "moonshot"),
        new("dashscope.aliyuncs.com", "dashscope"),
        new("aliyun", "dashscope"),
        new("fireworks.ai", "fireworks"),
        new("openrouter.ai", "openrouter"),
        new("openai.com", "openai")
    ];

    /// <summary>The profile's protocol as written, or <see cref="_DefaultProtocol" /> when it is blank.</summary>
    public static string ProtocolOf(Profile profile)
    {
        return string.IsNullOrWhiteSpace(profile.Protocol) ? _DefaultProtocol : profile.Protocol;
    }

    /// <summary>Whether <paramref name="profile" /> selects the Responses protocol client (the value is matched ignoring case).</summary>
    public static bool IsResponses(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return string.Equals(profile.Protocol, Profile.ResponsesProtocol, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="profile" /> selects the Anthropic Messages client (the value is matched ignoring case).</summary>
    public static bool IsAnthropic(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return string.Equals(profile.Protocol, Profile.AnthropicProtocol, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     The endpoint requests of <paramref name="profile" /> go to: its <c>endpoint</c> as resolved, except that a blank
    ///     one on an <c>anthropic</c> profile is the default Anthropic provider, the trimmed
    ///     <see cref="AnthropicMessagesClient.BaseUrlVariable" /> when it is non-blank, else
    ///     <see cref="AnthropicMessagesClient.DefaultEndpoint" />. The variable is read for <c>anthropic</c> profiles only.
    /// </summary>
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

    /// <summary>
    ///     Whether <paramref name="profile" /> signs its requests with the ChatGPT sign-in: its provider definition has
    ///     <c>auth: "chatgpt"</c> (the resolved profile's <see cref="Profile.Auth" />).
    /// </summary>
    public static bool UsesChatGptSignIn(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return profile.Auth == ProviderDefinition.ChatGptAuth;
    }

    /// <summary>
    ///     The origin <c>&lt;provider&gt;|&lt;model&gt;|&lt;protocol&gt;</c> a client built for <paramref name="profile" />
    ///     stamps on its assistant messages, whichever protocol client that is.
    /// </summary>
    public static string OriginFor(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var provider = ResolveOriginProvider(profile, ResolveProvider(profile, null));

        return Origin(provider, profile.Model ?? "default", ProtocolOf(profile));
    }

    public static string Origin(string originProvider, string modelId, string protocol)
    {
        return $"{originProvider}|{modelId}|{protocol}";
    }

    public static string ResolveOriginProvider(Profile profile, string provider)
    {
        var effective = EffectiveEndpoint(profile);
        if (provider != "custom" || string.IsNullOrWhiteSpace(effective))
        {
            return provider;
        }

        // Classification remains "custom"; reasoning provenance must distinguish its actual endpoint.
        var endpoint = effective.TrimEnd('/');
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            endpoint = uri.AbsoluteUri.TrimEnd('/');
        }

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

    /// <summary>The non-blank text of the profile's <c>provider</c> extra, or null.</summary>
    private static string? ExtrasProvider(Profile profile)
    {
        if (profile.Extras == null || !profile.Extras.TryGetValue("provider", out var value) || value == null)
        {
            return null;
        }

        var name = value.ToString()!;

        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>The provider a lower-cased endpoint names, or null for an endpoint no known provider serves.</summary>
    private static string? ProviderOfEndpoint(string endpoint)
    {
        // The ChatGPT subscription endpoint, whichever way the profile signs its requests.
        if (IsOnChatGptHost(endpoint))
        {
            return _ChatGptProvider;
        }

        if (IsOnHost(endpoint, "api.anthropic.com"))
        {
            return _AnthropicProvider;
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

    /// <summary>Whether <paramref name="msg" /> is stamped with <paramref name="origin" /> (provider, model and protocol, ignoring case).</summary>
    public static bool HasOrigin(ChatMessage msg, string origin)
    {
        if (msg.AdditionalProperties == null || !msg.AdditionalProperties.TryGetValue(OriginKey, out var value))
        {
            return false;
        }

        // An origin restored from a session file comes back as a JsonElement string.
        var stamped = value switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
            _ => null
        };

        return string.Equals(stamped, origin, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Applies the profile's header extras (<c>sessionAffinity</c> and its spellings, <c>header:&lt;name&gt;</c>,
    ///     <c>x-*</c> and the <c>headers</c> object). With <paramref name="replace" />, an extra replaces a header the
    ///     request already has; without it, the value is added, as Chat Completions always did.
    /// </summary>
    public static void ApplyHeaderExtras(HttpRequestMessage request, Profile profile, bool replace = false)
    {
        if (profile.Extras == null)
        {
            return;
        }

        foreach (var (key, value) in profile.Extras)
        {
            if (value != null)
            {
                ApplyHeaderExtra(request.Headers, key, value, replace);
            }
        }
    }

    /// <summary>Applies one extra, if it is a header extra; any other extra is left for the body.</summary>
    private static void ApplyHeaderExtra(HttpRequestHeaders headers, string key, object value, bool replace)
    {
        if (_affinitySpellings.Contains(key))
        {
            var affinity = value.ToString() ?? string.Empty;
            SetHeader(headers, "session-affinity", affinity, replace);
            SetHeader(headers, "x-session-affinity", affinity, replace);
        }
        else if (key.StartsWith("header:", StringComparison.OrdinalIgnoreCase))
        {
            SetHeader(headers, key["header:".Length..], value.ToString(), replace);
        }
        else if (key.StartsWith("x-", StringComparison.OrdinalIgnoreCase))
        {
            SetHeader(headers, key, value.ToString(), replace);
        }
        else if (string.Equals(key, "headers", StringComparison.OrdinalIgnoreCase))
        {
            ApplyHeadersObject(headers, value, replace);
        }
    }

    /// <summary>Applies each entry of the <c>headers</c> extra, a JSON object or a dictionary; a null entry is skipped.</summary>
    private static void ApplyHeadersObject(HttpRequestHeaders headers, object value, bool replace)
    {
        if (value is JsonElement { ValueKind: JsonValueKind.Object } element)
        {
            foreach (var property in element.EnumerateObject())
            {
                SetHeader(headers, property.Name, property.Value.GetString() ?? property.Value.ToString(), replace);
            }
        }
        else if (value is IDictionary<string, object?> entries)
        {
            foreach (var (name, entry) in entries)
            {
                if (entry != null)
                {
                    SetHeader(headers, name, entry.ToString(), replace);
                }
            }
        }
    }

    /// <summary>Adds a header value; with <paramref name="replace" />, any value the request already has is removed first.</summary>
    private static void SetHeader(HttpRequestHeaders headers, string name, string? value, bool replace)
    {
        if (replace)
        {
            headers.Remove(name);
        }

        headers.TryAddWithoutValidation(name, value);
    }

    /// <summary>
    ///     The profile's extras that go into a request body, in order: every one with a value that is neither a header extra
    ///     nor a client flag.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, object>> BodyExtras(Profile profile)
    {
        if (profile.Extras == null)
        {
            yield break;
        }

        foreach (var (key, value) in profile.Extras)
        {
            if (value != null && !IsHeaderExtra(key) && !IsClientFlagExtra(key))
            {
                yield return new KeyValuePair<string, object>(key, value);
            }
        }
    }

    /// <summary>Extras that become request headers; they are never copied into the request body.</summary>
    public static bool IsHeaderExtra(string key)
    {
        return _affinitySpellings.Contains(key)
               || key.StartsWith("x-", StringComparison.OrdinalIgnoreCase)
               || key.StartsWith("header:", StringComparison.OrdinalIgnoreCase)
               || string.Equals(key, "headers", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Extras a client interprets as its own flags; they are never forwarded into the request body.</summary>
    public static bool IsClientFlagExtra(string key)
    {
        return string.Equals(key, ChatCompletionsClient.StreamUsageExtra, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>429 and 500–504: retried, but only before the first SSE event.</summary>
    public static bool IsTransientStatusCode(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;

        return code == 429 || (code >= 500 && code <= 504);
    }

    /// <summary>
    ///     The wait before retry number <paramref name="attempt" />: <c>Retry-After</c> when the response has one (a date
    ///     is measured on <paramref name="time" />, the system clock by default), else exponential.
    /// </summary>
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

    /// <summary>
    ///     Sends <paramref name="request" /> until its stream has produced a first SSE event (or ended cleanly). Each attempt
    ///     is prepared afresh (<see cref="SseRequest.PrepareRequest" />: a ChatGPT sign-in is asked again) and gets a fresh
    ///     <c>MessageId</c>. A network error, a status <see cref="SseRequest.IsTransient" /> accepts, a connection that
    ///     drops before the first event, and a first event <see cref="SseRequest.IsTransientFirstEvent" /> accepts are
    ///     retried with backoff up to <see cref="SseRequest.MaxRetries" /> times; nothing after the first event is. A
    ///     retried first event has no <c>Retry-After</c>, so its wait is the exponential backoff. Once the retries are
    ///     spent, that first event goes to the stream state like any other. Any other non-success status throws
    ///     (<see cref="ThrowForStatusAsync" />) with the attempt's secret cut out and <see cref="SseRequest.FailureHint" />
    ///     appended.
    /// </summary>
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

    /// <summary>
    ///     Sends one attempt of <paramref name="request" />. A network error or a transient status that
    ///     <paramref name="canRetry" /> lets through gives no response, only the <c>Retry-After</c> to back off with (null for
    ///     none); any other non-success status throws.
    /// </summary>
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
            await ThrowForStatusAsync(response, cancellationToken, prepared.Secret, request.FailureHint(response.StatusCode));
        }

        return new SendOutcome(response, null);
    }

    /// <summary>
    ///     Reads the first event of <paramref name="opened" />. A connection that drops before it, or a first event
    ///     <paramref name="isTransientFirstEvent" /> accepts, when <paramref name="canRetry" />, disposes the event and the
    ///     attempt and gives false; any other failure disposes the attempt and propagates.
    /// </summary>
    private static async Task<bool> TryReadFirstEventAsync(SseAttempt opened, Func<SseEvent, bool>? isTransientFirstEvent, bool canRetry,
        CancellationToken cancellationToken)
    {
        try
        {
            await opened.ReadFirstEventAsync(cancellationToken);
            if (canRetry && opened.HasFirstEvent && isTransientFirstEvent is { } isTransient && isTransient(opened.Events.Current.Data))
            {
                // A transient failure reported as the first event: nothing was streamed, so the request can be sent again.
                opened.Events.Current.Data.Dispose();
                await opened.DisposeAsync();

                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && canRetry && !cancellationToken.IsCancellationRequested)
        {
            // The connection dropped before any event arrived: nothing was streamed, so the request can be sent again.
            await opened.DisposeAsync();

            return false;
        }
        catch
        {
            await opened.DisposeAsync();

            throw;
        }
    }

    /// <summary>
    ///     The non-streaming response of a protocol client: the streamed updates collected into one assistant message
    ///     (reasoning text with any protected data, then text, then the tool calls), stamped with <paramref name="origin" />,
    ///     with the last message id and finish reason the stream reported and its usage.
    /// </summary>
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

    /// <summary>A request body as <c>application/json; charset=utf-8</c> content, sent as it is.</summary>
    public static HttpContent JsonContent(byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        return content;
    }

    /// <summary>
    ///     Whether <paramref name="id" /> already matches <c>^[a-zA-Z0-9_-]+$</c> as a .NET regex does: one or more allowed
    ///     characters, where <c>$</c> also matches before a final line feed.
    /// </summary>
    public static bool IsValidId(string id)
    {
        var span = id.AsSpan();
        if (span.EndsWith('\n'))
        {
            span = span[..^1];
        }

        return span.Length > 0 && !span.ContainsAnyExcept(_idChars);
    }

    /// <summary><paramref name="id" /> with every character outside <c>[a-zA-Z0-9_-]</c> (each UTF-16 unit) replaced by <c>_</c>.</summary>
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

    /// <summary>
    ///     Disposes a non-success response and throws <see cref="HttpRequestException" /> carrying the status code and the
    ///     first 1000 characters of the body, so provider rejections (e.g. an unsupported request parameter) are diagnosable.
    ///     <paramref name="secret" />, the credential the request was signed with, is cut out of the body first, and
    ///     <paramref name="hint" /> (what to do next) is appended after <c>; </c>.
    /// </summary>
    private static async Task ThrowForStatusAsync(HttpResponseMessage response, CancellationToken cancellationToken, string? secret = null, string? hint = null)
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

    /// <summary>Replaces every occurrence of <paramref name="secret" /> in server-provided text with <c>[redacted]</c>.</summary>
    public static string Redact(string text, string? secret)
    {
        return string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(text) ? text : text.Replace(secret, "[redacted]", StringComparison.Ordinal);
    }

    public static bool TryConvertBool(object value, out bool result)
    {
        if (value is bool b)
        {
            result = b;

            return true;
        }

        if (value is JsonElement je && (je.ValueKind == JsonValueKind.True || je.ValueKind == JsonValueKind.False))
        {
            result = je.GetBoolean();

            return true;
        }

        if (bool.TryParse(value?.ToString(), out result))
        {
            return true;
        }

        result = false;

        return false;
    }

    public static bool IsSupportedJsonType(object value)
    {
        return value is string or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
            or JsonElement or IDictionary<string, object?> or IList<object?> or Array;
    }

    /// <summary>The text of a message: its text contents joined, else the message's own text.</summary>
    public static string ExtractText(ChatMessage msg)
    {
        var textItems = msg.Contents.OfType<TextContent>().ToList();

        if (textItems.Count > 0)
        {
            return string.Join(string.Empty, textItems.Select(t => t.Text ?? string.Empty));
        }

        return msg.Text ?? string.Empty;
    }

    /// <summary>A tool result as the string a provider is sent: a string as it is, anything else as JSON, null as empty.</summary>
    public static string ToolResultText(FunctionResultContent result)
    {
        if (result.Result is string text)
        {
            return text;
        }

        // A result restored from a session file comes back as a JsonElement string.
        if (result.Result is JsonElement { ValueKind: JsonValueKind.String } restored)
        {
            return restored.GetString() ?? string.Empty;
        }

        if (result.Result != null)
        {
            // A value of a type no metadata covers (reflection-based serialization is off) goes as its text in its place.
            return JsonFreeForm.ToJsonString(result.Result, _jsonOptions, unknownAsText: true);
        }

        return string.Empty;
    }

    /// <summary>A call's arguments as the JSON string a provider is sent; the raw text when they never parsed, else <c>{}</c>.</summary>
    public static string ArgumentsJson(FunctionCallContent call)
    {
        if (call.Arguments != null)
        {
            return JsonFreeForm.ToJsonString(call.Arguments, _jsonOptions, unknownAsText: true);
        }

        if (call.RawRepresentation is string rawArguments && !string.IsNullOrWhiteSpace(rawArguments))
        {
            return rawArguments;
        }

        return "{}";
    }

    /// <summary>One sent attempt: its successful response, or none and the <c>Retry-After</c> to back off with (null for none).</summary>
    private readonly record struct SendOutcome(HttpResponseMessage? Response, RetryConditionHeaderValue? RetryAfter);
}
