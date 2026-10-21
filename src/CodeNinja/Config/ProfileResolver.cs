using System.Text.RegularExpressions;

namespace CodeNinja.Config;

/// <summary>
///     Finds profiles by name in the merged <c>profiles</c> list (ignoring case), fills in their provider's defaults and
///     expands environment variable secrets (${VAR}).
/// </summary>
public static partial class ProfileResolver
{
    /// <summary>The profile named <paramref name="profileName" />, ignoring case; null when there is none.</summary>
    public static Profile? Find(Settings settings, string profileName)
    {
        return settings.Profiles?.FirstOrDefault(p => string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Resolves a profile by name from the given settings: its provider's defaults filled in, then environment variable
    ///     references replaced. Throws <see cref="KeyNotFoundException" /> when no profile has the name, and
    ///     <see cref="UnsetEnvironmentVariableException" /> if any referenced variable is unset.
    /// </summary>
    public static Profile ResolveProfile(Settings settings, string profileName)
    {
        var profile = Find(settings, profileName)
                      ?? throw new KeyNotFoundException($"Profile '{DisplayText.Safe(profileName)}' not found in settings.");

        return ResolveProfile(profile, profile.Name);
    }

    /// <summary>
    ///     The settings name of the profile, since profile lookups ignore case; else the name as given.
    /// </summary>
    public static string CanonicalProfileName(Settings settings, string profileName)
    {
        return Find(settings, profileName)?.Name ?? profileName;
    }

    /// <summary>
    ///     <paramref name="profile" /> with its built-in API provider's defaults (<see cref="KnownProviders.Api" />) in each
    ///     of <c>endpoint</c>, <c>apiKey</c> and <c>protocol</c> it leaves null or blank; a custom provider or a harness has
    ///     none. No <c>${VAR}</c> is expanded.
    /// </summary>
    public static Profile WithProviderDefaults(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (KnownProviders.FindApi(profile.Provider) is not { } provider)
        {
            return profile;
        }

        return profile with
        {
            Endpoint = OrDefault(profile.Endpoint, provider.Endpoint),
            ApiKey = OrDefault(profile.ApiKey, provider.ApiKey),
            Protocol = OrDefault(profile.Protocol, provider.Protocol)
        };
    }

    /// <summary><paramref name="value" />, or <paramref name="providerDefault" /> when it is null or blank.</summary>
    private static string? OrDefault(string? value, string? providerDefault)
    {
        return string.IsNullOrWhiteSpace(value) ? providerDefault : value;
    }

    /// <summary>
    ///     Resolves a profile instance: its provider's defaults filled in (<see cref="WithProviderDefaults" />), then ${VAR}
    ///     environment references replaced in its endpoint, key and string extras.
    ///     Throws UnsetEnvironmentVariableException if any referenced variable is unset.
    /// </summary>
    public static Profile ResolveProfile(Profile profile, string? profileName = null)
    {
        var filled = WithProviderDefaults(profile);
        var name = profileName ?? (string.IsNullOrEmpty(profile.Name) ? null : profile.Name);

        Dictionary<string, object?>? resolvedExtras = null;
        if (filled.Extras != null)
        {
            resolvedExtras = new Dictionary<string, object?>(filled.Extras);
            foreach (var (key, value) in filled.Extras)
            {
                if (value is string text)
                {
                    resolvedExtras[key] = ExpandEnv(text, name);
                }
            }
        }

        return filled with
        {
            Endpoint = ExpandEnv(filled.Endpoint, name),
            ApiKey = ExpandEnv(filled.ApiKey, name),
            Extras = resolvedExtras
        };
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
