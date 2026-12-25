using System.Diagnostics.CodeAnalysis;

namespace CodeNinja.Config;

public static class StartProfileChooser
{
    private const string _SignInNeed = "codeninja login chatgpt";

    public static string NoProfilesError(string userSettingsPath)
    {
        return $"error: no model profiles are defined; add a \"profiles\" array to {DisplayText.Safe(userSettingsPath)} ('codeninja profiles defaults' prints the shipped ones)";
    }

    // Profile selection must stay offline. Check local credentials only.
    public static bool TryChoose(Settings settings, Func<Profile, bool> hasSignIn, [NotNullWhen(true)] out Choice? choice, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(hasSignIn);

        var needs = new List<string>();
        string? reason = null;

        foreach (var candidate in settings.Profiles ?? [])
        {
            if (candidate.IsSub)
            {
                continue;
            }

            var name = candidate.Name;
            string need;
            try
            {
                var resolved = ProfileResolver.ResolveProfile(settings, candidate);
                if (hasSignIn(resolved))
                {
                    error = null;
                    choice = new Choice(name, resolved, StartNote(reason, name));

                    return true;
                }

                need = _SignInNeed;
                reason ??= $"there is no usable ChatGPT sign-in for '{DisplayText.Safe(name)}'";
            }
            catch (UnsetEnvironmentVariableException ex)
            {
                need = ex.VariableName;
                reason ??= $"{DisplayText.Safe(ex.VariableName)} is not set for '{DisplayText.Safe(name)}'";
            }

            needs.Add($"{DisplayText.Safe(name)} needs {DisplayText.Safe(need)}");
        }

        choice = null;
        error = needs.Count == 0
            ? $"no model profile is usable: no profile has type '{Profile.MainType}'; add one, or choose a profile with --profile or defaultProfile"
            : $"no model profile is usable: {string.Join("; ", needs)}; set one, or choose a profile with --profile or defaultProfile";

        return false;
    }

    private static string? StartNote(string? reason, string name)
    {
        return reason == null ? null : $"note: no profile chosen and {reason}; using '{DisplayText.Safe(name)}'";
    }

    public sealed record Choice(string Name, Profile Profile, string? Note);
}
