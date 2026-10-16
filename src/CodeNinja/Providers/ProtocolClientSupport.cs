using System.Buffers;
using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     What every protocol client shares (AD-4): the origin an assistant message is stamped with and the check of that
///     stamp, provider resolution (with the effective endpoint of an <c>anthropic</c> profile), header and body extras
///     classification, the request that is retried only before its first SSE event, the non-success throw, the collected
///     response, and the string forms of tool results and call arguments. One copy, so <see cref="ChatCompletionsClient" />,
///     <see cref="ResponsesClient" /> and <see cref="AnthropicMessagesClient" /> cannot drift apart.
/// </summary>
internal static class ProtocolClientSupport
{
    /// <summary>The key of the origin stamp on updates and assistant messages (AD-3).</summary>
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
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>The extras keys that set the session-affinity headers, matched ignoring case.</summary>
    private static readonly FrozenSet<string> _affinitySpellings =
        new[] { "sessionAffinity", "session-affinity", "session_affinity", "x-session-affinity" }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The characters a wire id may hold where the API requires <c>^[a-zA-Z0-9_-]+$</c>.</summary>
    private static readonly SearchValues<char> _idChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-");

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
    ///     The endpoint requests of <paramref name="profile" /> go to: <c>provider.endpoint</c> as written, except that a blank
    ///     one on an <c>anthropic</c> profile is the default Anthropic provider, the trimmed
    ///     <see cref="AnthropicMessagesClient.BaseUrlVariable" /> when it is non-blank, else
    ///     <see cref="AnthropicMessagesClient.DefaultEndpoint" />. The variable is read for <c>anthropic</c> profiles only.
    /// </summary>
    public static string? EffectiveEndpoint(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var endpoint = profile.Provider?.Endpoint;
        if (!string.IsNullOrWhiteSpace(endpoint) || !IsAnthropic(profile))
        {
            return endpoint;
        }

        var baseUrl = Environment.GetEnvironmentVariable(AnthropicMessagesClient.BaseUrlVariable);

        return string.IsNullOrWhiteSpace(baseUrl) ? AnthropicMessagesClient.DefaultEndpoint : baseUrl.Trim();
    }

    /// <summary>Whether <paramref name="profile" /> signs its requests with the ChatGPT sign-in (<c>provider.auth: "chatgpt"</c>).</summary>
    public static bool UsesChatGptSignIn(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return string.Equals(profile.Provider?.Auth, ProviderSettings.ChatGptAuth, StringComparison.Ordinal);
    }

    /// <summary>
    ///     The origin <c>&lt;provider&gt;|&lt;model&gt;|&lt;protocol&gt;</c> a client built for <paramref name="profile" />
    ///     stamps on its assistant messages (AD-3), whichever protocol client that is.
    /// </summary>
    public static string OriginFor(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var provider = ResolveOriginProvider(profile, ResolveProvider(profile, null));

        return Origin(provider, profile.ModelId ?? "default", ProtocolOf(profile));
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

        if (profile.Extras != null && profile.Extras.TryGetValue("provider", out var p) && p != null)
        {
            var pStr = p.ToString()!;

            if (!string.IsNullOrWhiteSpace(pStr))
            {
                return pStr;
            }
        }

        var endpoint = EffectiveEndpoint(profile)?.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(endpoint))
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

            if (endpoint.Contains("bigmodel.cn") || endpoint.Contains("zhipu"))
            {
                return "zhipu";
            }

            if (endpoint.Contains("deepseek.com"))
            {
                return "deepseek";
            }

            if (endpoint.Contains("moonshot.cn") || endpoint.Contains("kimi"))
            {
                return "moonshot";
            }

            if (endpoint.Contains("dashscope.aliyuncs.com") || endpoint.Contains("aliyun"))
            {
                return "dashscope";
            }

            if (endpoint.Contains("fireworks.ai"))
            {
                return "fireworks";
            }

            if (endpoint.Contains("openrouter.ai"))
            {
                return "openrouter";
            }

            if (endpoint.Contains("openai.com"))
            {
                return "openai";
            }
        }
        else if (UsesChatGptSignIn(profile))
        {
            // No endpoint with the ChatGPT sign-in means the subscription endpoint.
            return _ChatGptProvider;
        }

        return "custom";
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

        void Add(string name, string? value)
        {
            if (replace)
            {
                request.Headers.Remove(name);
            }

            request.Headers.TryAddWithoutValidation(name, value);
        }

        foreach (var (key, value) in profile.Extras)
        {
            if (value == null)
            {
                continue;
            }

            if (_affinitySpellings.Contains(key))
            {
                var strVal = value.ToString() ?? string.Empty;
                Add("session-affinity", strVal);
                Add("x-session-affinity", strVal);
            }
            else if (key.StartsWith("header:", StringComparison.OrdinalIgnoreCase))
            {
                var headerName = key["header:".Length..];
                Add(headerName, value.ToString());
            }
            else if (key.StartsWith("x-", StringComparison.OrdinalIgnoreCase))
            {
                Add(key, value.ToString());
            }
            else if (string.Equals(key, "headers", StringComparison.OrdinalIgnoreCase))
            {
                if (value is JsonElement je && je.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in je.EnumerateObject())
                    {
                        Add(prop.Name, prop.Value.GetString() ?? prop.Value.ToString());
                    }
                }
                else if (value is IDictionary<string, object?> dict)
                {
                    foreach (var (hName, hVal) in dict)
                    {
                        if (hVal != null)
                        {
                            Add(hName, hVal.ToString());
                        }
                    }
                }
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
    private static TimeSpan GetBackoff(TimeSpan initialBackoff, int attempt, RetryConditionHeaderValue? retryAfter = null,
        TimeProvider? time = null)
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
    ///     Sends the request until its stream has produced a first SSE event (or ended cleanly) (B1). Each attempt is
    ///     prepared afresh (<paramref name="prepareRequest" />: a ChatGPT sign-in is asked again) and gets a fresh
    ///     <c>MessageId</c>. A network error, a status <paramref name="isTransient" /> accepts, and a connection that drops
    ///     before the first event are retried with backoff up to <paramref name="maxRetries" /> times; nothing after the
    ///     first event is. Any other non-success status throws (<see cref="ThrowForStatusAsync" />) with the attempt's
    ///     secret cut out and <paramref name="failureHint" /> appended.
    /// </summary>
    public static async Task<SseAttempt> OpenAsync(HttpClient httpClient,
        Func<CancellationToken, ValueTask<PreparedRequest>> prepareRequest, Func<HttpStatusCode, bool> isTransient,
        Func<HttpStatusCode, string?> failureHint, int maxRetries, TimeSpan initialBackoff,
        CancellationToken cancellationToken, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        for (var attempt = 1;; attempt++)
        {
            var messageId = $"msg_{Guid.NewGuid():N}";

            // A ChatGptSignInException fails the turn with its own message; signing in is not something a retry fixes.
            var (request, secret) = await prepareRequest(cancellationToken);
            using (request)
            {
                HttpResponseMessage response;
                try
                {
                    response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        ;
                }
                catch (HttpRequestException) when (attempt <= maxRetries)
                {
                    await Task.Delay(GetBackoff(initialBackoff, attempt, null, time), time, cancellationToken);

                    continue;
                }

                if (isTransient(response.StatusCode) && attempt <= maxRetries)
                {
                    var retryAfter = response.Headers.RetryAfter;
                    response.Dispose();
                    await Task.Delay(GetBackoff(initialBackoff, attempt, retryAfter, time), time, cancellationToken);

                    continue;
                }

                // A "prompt is too long" rejection keeps its body, so ContextOverflow recognizes it.
                if (!response.IsSuccessStatusCode)
                {
                    await ThrowForStatusAsync(response, cancellationToken, secret, failureHint(response.StatusCode));
                }

                var opened = new SseAttempt(response, messageId, secret);
                try
                {
                    await opened.ReadFirstEventAsync(cancellationToken);

                    return opened;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException && attempt <= maxRetries &&
                                           !cancellationToken.IsCancellationRequested)
                {
                    // The connection dropped before any event arrived: nothing was streamed, so the request can be sent again.
                    await opened.DisposeAsync();
                    await Task.Delay(GetBackoff(initialBackoff, attempt, null, time), time, cancellationToken);
                }
                catch
                {
                    await opened.DisposeAsync();

                    throw;
                }
            }
        }
    }

    /// <summary>
    ///     The non-streaming response of a protocol client: the streamed updates collected into one assistant message
    ///     (reasoning text with any protected data, then text, then the tool calls), stamped with <paramref name="origin" />,
    ///     with the last message id and finish reason the stream reported and its usage.
    /// </summary>
    public static async Task<ChatResponse> CollectAsync(IAsyncEnumerable<ChatResponseUpdate> updates, string effectiveModelId,
        string origin)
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

    /// <summary>A request body as <c>application/json; charset=utf-8</c> content, sent as it is (A18).</summary>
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
    private static async Task ThrowForStatusAsync(HttpResponseMessage response, CancellationToken cancellationToken,
        string? secret = null, string? hint = null)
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
        if (result.Result is string strRes)
        {
            return strRes;
        }

        if (result.Result is JsonElement { ValueKind: JsonValueKind.String } strElement)

            // A result restored from a session file comes back as a JsonElement string.
        {
            return strElement.GetString() ?? string.Empty;
        }

        if (result.Result != null)
        {
            return JsonSerializer.Serialize(result.Result, _jsonOptions);
        }

        return string.Empty;
    }

    /// <summary>A call's arguments as the JSON string a provider is sent; the raw text when they never parsed, else <c>{}</c>.</summary>
    public static string ArgumentsJson(FunctionCallContent call)
    {
        if (call.Arguments != null)
        {
            return JsonSerializer.Serialize(call.Arguments, _jsonOptions);
        }

        if (call.RawRepresentation is string rawArgs && !string.IsNullOrWhiteSpace(rawArgs))
        {
            return rawArgs;
        }

        return "{}";
    }
}
