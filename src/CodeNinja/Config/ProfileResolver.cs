using System.Buffers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeNinja.Config;

/// <summary>
///     Finds profiles by name in the merged <c>profiles</c> list (ignoring case), fills in their provider definition
///     (<c>providers.&lt;name&gt;</c>) and expands environment variable secrets (${VAR}).
/// </summary>
public static partial class ProfileResolver
{
    /// <summary>The profile named <paramref name="profileName" />, ignoring case; null when there is none.</summary>
    public static Profile? Find(Settings settings, string profileName)
    {
        return settings.Profiles?.FirstOrDefault(p => string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The provider definition named <paramref name="name" />, matched exactly; null when there is none.</summary>
    public static ProviderDefinition? FindProvider(Settings settings, string? name)
    {
        return name is not null && settings.Providers?.TryGetValue(name, out var provider) == true ? provider : null;
    }

    /// <summary>
    ///     Resolves a profile by name from the given settings: its provider definition filled in, then environment variable
    ///     references replaced. Throws <see cref="KeyNotFoundException" /> when no profile has the name, and
    ///     <see cref="UnsetEnvironmentVariableException" /> if any referenced variable is unset.
    /// </summary>
    public static Profile ResolveProfile(Settings settings, string profileName)
    {
        var profile = Find(settings, profileName)
                      ?? throw new KeyNotFoundException($"Profile '{DisplayText.Safe(profileName)}' not found in settings.");

        return ResolveProfile(settings, profile);
    }

    /// <summary>
    ///     The settings name of the profile, since profile lookups ignore case; else the name as given.
    /// </summary>
    public static string CanonicalProfileName(Settings settings, string profileName)
    {
        return Find(settings, profileName)?.Name ?? profileName;
    }

    /// <summary>
    ///     <paramref name="profile" /> with the runtime values of its provider definition (<see cref="FindProvider" />):
    ///     <c>Endpoint</c>, <c>ApiKey</c>, <c>Protocol</c> (<c>responses</c> for a blank one with <c>auth: "chatgpt"</c>)
    ///     and <c>Auth</c>, each where the profile has none (a settings file never sets them; code may). A harness, or a
    ///     provider with no definition, adds nothing. No <c>${VAR}</c> is expanded.
    /// </summary>
    public static Profile WithProviderDefaults(Settings settings, Profile profile)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(profile);
        if (FindProvider(settings, profile.Provider) is not { } provider)
        {
            return profile;
        }

        // The ChatGPT sign-in speaks only the Responses protocol, so a blank one means it there.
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

    /// <summary>
    ///     Resolves a profile instance: its provider definition filled in (<see cref="WithProviderDefaults" />), then ${VAR}
    ///     environment references replaced in its endpoint, key, direct string extras and string entries of
    ///     <c>extras.headers</c>.
    ///     Throws UnsetEnvironmentVariableException if any referenced variable is unset.
    /// </summary>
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

    /// <summary>
    ///     The line that refuses a <c>sub</c> profile as a root session's profile: at start, through <c>/profile</c> and on
    ///     resume.
    /// </summary>
    public static string SubProfileRefusal(string profileName)
    {
        return $"profile '{DisplayText.Safe(profileName)}' has type '{Profile.SubType}' and only runs sub-agents";
    }

    /// <summary>
    ///     Expands ${VAR} references in the input string.
    ///     If an environment variable is unset or empty, throws UnsetEnvironmentVariableException.
    /// </summary>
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
