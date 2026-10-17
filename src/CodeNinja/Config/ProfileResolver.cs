using System.Text.RegularExpressions;
using CodeNinja.Exceptions;
using CodeNinja.Utilities;

namespace CodeNinja.Config;

/// <summary>
///     Resolves profile definitions and expands environment variable secrets (${VAR}).
/// </summary>
public static partial class ProfileResolver
{
    /// <summary>
    ///     Resolves a profile by name from the given settings, replacing environment variable references.
    ///     Throws UnsetEnvironmentVariableException if any referenced variable is unset.
    /// </summary>
    public static Profile ResolveProfile(Settings settings, string profileName)
    {
        if (settings.Profiles == null || !settings.Profiles.TryGetValue(profileName, out var profile))
        {
            throw new KeyNotFoundException($"Profile '{DisplayText.Safe(profileName)}' not found in settings.");
        }

        return ResolveProfile(profile, profileName);
    }

    /// <summary>
    ///     The settings key that names the profile, since profile lookups ignore case; else the name as given.
    /// </summary>
    public static string CanonicalProfileName(Settings settings, string profileName)
    {
        return settings.Profiles?.Keys.FirstOrDefault(k => string.Equals(k, profileName, StringComparison.OrdinalIgnoreCase)) ?? profileName;
    }

    /// <summary>
    ///     Resolves a profile instance, replacing ${VAR} environment references.
    ///     Throws UnsetEnvironmentVariableException if any referenced variable is unset.
    /// </summary>
    public static Profile ResolveProfile(Profile profile, string? profileName = null)
    {
        var resolvedApiKey = ExpandEnv(profile.ApiKey, profileName);

        ProviderSettings? resolvedProvider = null;
        if (profile.Provider != null)
        {
            resolvedProvider = profile.Provider with
            {
                Endpoint = ExpandEnv(profile.Provider.Endpoint, profileName),
                ApiKey = ExpandEnv(profile.Provider.ApiKey, profileName)
            };
        }

        // Also if profile.ApiKey was set, sync with provider if provider.ApiKey was null
        if (resolvedApiKey != null && resolvedProvider != null && resolvedProvider.ApiKey == null)
        {
            resolvedProvider = resolvedProvider with { ApiKey = resolvedApiKey };
        }

        Dictionary<string, object?>? resolvedExtras = null;
        if (profile.Extras != null)
        {
            resolvedExtras = new Dictionary<string, object?>(profile.Extras);
            foreach (var (key, value) in profile.Extras)
            {
                if (value is string text)
                {
                    resolvedExtras[key] = ExpandEnv(text, profileName);
                }
            }
        }

        return profile with
        {
            ApiKey = resolvedApiKey ?? resolvedProvider?.ApiKey,
            Provider = resolvedProvider,
            Extras = resolvedExtras
        };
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
