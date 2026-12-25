using System.Buffers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeNinja.Config;

public static partial class ProfileResolver
{
    public static Profile? Find(Settings settings, string profileName)
    {
        return settings.Profiles?.FirstOrDefault(p => string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase));
    }

    public static ProviderDefinition? FindProvider(Settings settings, string? name)
    {
        return name is not null && settings.Providers?.TryGetValue(name, out var provider) == true ? provider : null;
    }

    public static Profile ResolveProfile(Settings settings, string profileName)
    {
        var profile = Find(settings, profileName)
                      ?? throw new KeyNotFoundException($"Profile '{DisplayText.Safe(profileName)}' not found in settings.");

        return ResolveProfile(settings, profile);
    }

    // A case-insensitive lookup can match a spelling different from the one in settings.
    public static string CanonicalProfileName(Settings settings, string profileName)
    {
        return Find(settings, profileName)?.Name ?? profileName;
    }

    // Profiles created in code may already have connection details that must take precedence.
    public static Profile WithProviderDefaults(Settings settings, Profile profile)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(profile);
        if (FindProvider(settings, profile.Provider) is not { } provider)
        {
            return profile;
        }

        // ChatGPT sign-in supports only the Responses protocol.
        var protocol = string.IsNullOrWhiteSpace(provider.Protocol) && provider.Auth == ProviderDefinition.ChatGptAuth
            ? Profile.ResponsesProtocol
            : provider.Protocol;

        return profile with
        {
            Endpoint = profile.Endpoint ?? provider.Endpoint,
            ApiKey = profile.ApiKey ?? provider.ApiKey,
            Protocol = profile.Protocol ?? protocol,
            Auth = profile.Auth ?? provider.Auth
        };
    }

    public static Profile ResolveProfile(Settings settings, Profile profile)
    {
        var filled = WithProviderDefaults(settings, profile);
        var name = string.IsNullOrEmpty(profile.Name) ? null : profile.Name;

        Dictionary<string, JsonElement>? resolvedExtras = null;
        if (filled.Extras != null)
        {
            resolvedExtras = new Dictionary<string, JsonElement>(filled.Extras);
            foreach (var (key, value) in filled.Extras)
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    resolvedExtras[key] = JsonValues.FromString(ExpandEnv(value.GetString(), name));
                }
                else if (string.Equals(key, "headers", StringComparison.OrdinalIgnoreCase) && value.ValueKind == JsonValueKind.Object)
                {
                    resolvedExtras[key] = ExpandHeadersObject(value, name);
                }
            }
        }

        return filled with
        {
            EffectiveEffort = filled.MatchEffort(settings.Effort),
            Endpoint = ExpandEnv(filled.Endpoint, name),
            ApiKey = ExpandEnv(filled.ApiKey, name),
            Extras = resolvedExtras
        };
    }

    private static JsonElement ExpandHeadersObject(JsonElement headers, string? profileName)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in headers.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    writer.WriteStringValue(ExpandEnv(property.Value.GetString(), profileName));
                }
                else
                {
                    property.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return JsonElement.Parse(buffer.WrittenSpan);
    }

    public static string SubProfileRefusal(string profileName)
    {
        return $"profile '{DisplayText.Safe(profileName)}' has type '{Profile.SubType}' and only runs sub-agents";
    }

    public static string? ExpandEnv(string? input, string? profileName = null)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        return EnvVarRegex().Replace(input, match =>
        {
            var variableName = match.Groups[1].Value;
            var value = Environment.GetEnvironmentVariable(variableName);

            if (string.IsNullOrEmpty(value))
            {
                throw new UnsetEnvironmentVariableException(variableName, profileName);
            }

            return value;
        });
    }

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex EnvVarRegex();
}
