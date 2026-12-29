using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

// Keep the public HTTP/stream exception and status. Only a typed, local cause can authorize a
// repair, never the text of an exception (which can include prompts or provider advice).
internal sealed class RequestRejectionException(string? parameter, bool canRetry) : Exception(parameter == null
    ? "invalid_prompt: The provider flagged the prompt under its usage policy."
    : $"The provider rejected the optional parameter '{parameter}'.")
{
    public string? Parameter { get; } = parameter;
    public bool CanRetry { get; } = canRetry;
    public string Cause => Parameter == null ? "invalidPrompt" : "unsupportedParameter";
    public string RetryReason => Parameter == null ? "prompt flagged by provider; requesting only permissible work" : $"provider rejected {Parameter}; omitting it";
}

// Check the actual wire request, including profile overrides. Never persist an omission across calls.
internal sealed partial class RequestRecovery(byte[] body, bool allowPromptRepair, bool chatCompletions)
{
    private const string _OmissionsKey = "cn.omittedParameters";
    private sealed record Omissions(string[] Names);

    public static ChatOptions WithoutParameter(ChatOptions? options, string parameter)
    {
        var copy = options?.Clone() ?? new ChatOptions();
        var properties = copy.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        var previous = properties.TryGetValue(_OmissionsKey, out var value) && value is Omissions omissions ? omissions.Names : [];
        properties[_OmissionsKey] = new Omissions([.. previous, parameter]);
        return copy;
    }

    public static void Apply(ChatOptions? options, Action<string> clear, Dictionary<string, JsonElement>? extras)
    {
        if (options?.AdditionalProperties?.TryGetValue(_OmissionsKey, out var value) == true && value is Omissions omissions)
        {
            foreach (var name in omissions.Names)
            {
                clear(name);
                extras?.Remove(name);
            }
        }
    }

    // Like a transient HTTP status: only the first event, before any output or reported usage.
    public static bool IsTransientFirstEvent(SseEvent item, bool anthropic = false)
    {
        if (item.IsBlank || item.IsDone)
        {
            return false;
        }
        try
        {
            var root = item.Json().RootElement;
            if (root.ValueKind != JsonValueKind.Object || !ValidMetadata(root) || !UnbilledAndEmpty(root))
            {
                return false;
            }
            var type = Text(root, "type") ?? item.EventType;
            if (root.TryGetProperty("response", out var response))
            {
                return type == "response.failed" && response.ValueKind == JsonValueKind.Object && UnbilledAndEmpty(response) &&
                    response.TryGetProperty("error", out var failure) && IsServerError(failure, anthropic);
            }
            if (type != "error" && (anthropic || type != "message"))
            {
                return false;
            }
            return root.TryGetProperty("error", out var error) ? IsServerError(error, anthropic) : type == "error" && IsServerError(root, anthropic);
        }
        catch (JsonException)
        {
            return false; // Let the protocol report malformed streams normally.
        }
    }

    private static bool IsServerError(JsonElement error, bool anthropic)
    {
        if (error.ValueKind != JsonValueKind.Object || !ValidMetadata(error) || !UnbilledAndEmpty(error))
        {
            return false;
        }
        var type = Text(error, "type");
        var code = Text(error, "code");
        if (type is not (null or "error") && !Transient(type))
        {
            return false;
        }
        return Transient(code ?? type);

        bool Transient(string? kind) => kind is "server_error" or "internal_server_error" or "overloaded_error" or "engine_overloaded" ||
            anthropic && kind is "rate_limit_error" or "api_error" or "timeout_error";
    }

    private static bool UnbilledAndEmpty(JsonElement source) =>
        (!source.TryGetProperty("usage", out var usage) || usage.ValueKind == JsonValueKind.Null) &&
        (!source.TryGetProperty("output", out var output) || output.ValueKind == JsonValueKind.Array && output.GetArrayLength() == 0) &&
        (!source.TryGetProperty("choices", out var choices) || choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() == 0);

    public RequestRejectionException? FromHttp(string text)
    {
        if (text.Length > ProtocolClientSupport.MaxErrorBodyChars)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && UnbilledAndEmpty(root) ? FromError(root) : null;
        }
        catch (JsonException)
        {
            // Some gateways return only a validation message, without a JSON envelope.
            return FromMessage(text, null, null);
        }
    }

    public RequestRejectionException? FromError(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var nested = root.TryGetProperty("error", out var error);
        if (!nested)
        {
            error = root;
        }
        if (error.ValueKind != JsonValueKind.Object || !ValidMetadata(error) ||
            nested && Text(root, "type") is not (null or "error" or "invalid_request_error"))
        {
            return null;
        }

        var type = Text(error, "type");
        var code = Text(error, "code");
        var message = Text(error, "message") ?? Text(error, "detail") ?? string.Empty;
        // Only a flat envelope uses 'error' as the event name rather than a category.
        if (!nested && type == "error")
        {
            type = null;
        }
        if (code == "invalid_prompt" && type is null or "invalid_request_error" && message.Contains("usage policy", StringComparison.OrdinalIgnoreCase))
        {
            // With only system messages the hint could be swallowed by an instructions override.
            using var request = JsonDocument.Parse(body);
            var canAppend = allowPromptRepair && request.RootElement.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Array && input.GetArrayLength() > 0;
            return new RequestRejectionException(null, canAppend);
        }
        if (type is "unsupported_parameter" or "unsupported_value" or "unknown_parameter")
        {
            code ??= type;
        }
        else if (type is not (null or "invalid_request_error" or "invalid_request"))
        {
            return null;
        }
        return FromMessage(message, code, Text(error, "param"));
    }

    private static bool ValidMetadata(JsonElement error)
    {
        return (!error.TryGetProperty("type", out var type) || type.ValueKind is JsonValueKind.String or JsonValueKind.Null) &&
               (!error.TryGetProperty("code", out var code) || code.ValueKind is JsonValueKind.String or JsonValueKind.Null) &&
               (!error.TryGetProperty("param", out var param) || param.ValueKind is JsonValueKind.String or JsonValueKind.Null);
    }

    private RequestRejectionException? FromMessage(string message, string? code, string? parameter)
    {
        if (code is not (null or "invalid_request_error" or "invalid_value" or "unsupported_parameter" or "unsupported_value" or "unknown_parameter"))
        {
            return null;
        }

        // Without a specific code, require an explicit rejection of this field, not a mention
        // anywhere in the provider's prose. A structured parameter must agree with the message.
        parameter = CanonicalName(parameter);
        var named = CanonicalName(UnsupportedField().Match(message).Groups["name"].Value);
        if (named is { Length: > 0 })
        {
            if (parameter != null && parameter != named)
            {
                return null;
            }
            parameter = named;
        }
        else if (code is not ("unsupported_parameter" or "unsupported_value" or "unknown_parameter"))
        {
            return null;
        }

        if (parameter is not ("temperature" or "top_p" or "top_k" or "presence_penalty" or "frequency_penalty" or "stream_options"))
        {
            return null;
        }
        return new RequestRejectionException(parameter, CanOmit(parameter));
    }

    private static string? CanonicalName(string? name)
    {
        var normalized = name?.ToLowerInvariant();
        return normalized == "stream_options.include_usage" ? "stream_options" : normalized;
    }

    private bool CanOmit(string parameter)
    {
        using var request = JsonDocument.Parse(body);
        if (!request.RootElement.TryGetProperty(parameter, out var value))
        {
            return false;
        }
        // Never drop other stream settings supplied by a profile.
        return parameter == "stream_options"
            ? chatCompletions && value.ValueKind == JsonValueKind.Object && value.GetPropertyCount() == 1 &&
              value.TryGetProperty("include_usage", out var usage) && usage.ValueKind == JsonValueKind.True
            : value.ValueKind == JsonValueKind.Number;
    }

    [GeneratedRegex("""
        ^\s*(?:
            (?: unsupported\s+(?:parameter|value)
              | (?:unknown|unrecognized)\s+(?:request\s+)?(?:parameter|argument|field)(?:\s+supplied)?
              | (?:(?:the|this)\s+)?(?:model|['"`]?[a-z_.-]*\d[\w.-]*['"`]?)\s+does\s+not\s+support(?:\s+(?:the\s+)?parameter)?
            )
            (?:\s*:\s*|\s+)['"`]?(?<name>\w+(?:\.\w+)*)['"`]?(?=[:\s,]|\.(?:\s|$)|$)
          | (?:the\s+)?(?:parameter\s+)?['"`]?(?<name>\w+(?:\.\w+)*)['"`]?(?:\s*:\s*|\s+)
            (?:(?:is\s+)?(?:not\s+supported|unsupported|not\s+permitted|not\s+allowed)|does\s+not\s+support|extra\s+inputs\s+are\s+not\s+permitted)\b
        )
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex UnsupportedField();

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
