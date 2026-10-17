using System.Diagnostics.CodeAnalysis;
using CodeNinja.Exceptions;
using CodeNinja.Utilities;

namespace CodeNinja.Config;

/// <summary>
///     The profile a new session starts with when none is chosen (no <c>--profile</c> and no <c>defaultProfile</c> in any
///     settings file): <see cref="BuiltInProfiles.DefaultName" /> when it is usable, else the first usable of
///     <see cref="BuiltInProfiles.StartCandidates" /> with a note that says why. Each candidate is taken from the merged
///     settings, so a file that replaces a built-in profile is honoured. Usable means it resolves without an unset
///     <c>${VAR}</c> and its ChatGPT sign-in, if it needs one, is usable. Nothing is sent to decide it.
/// </summary>
public static class StartProfileChooser
{
    private const string _SignInNeed = "codeninja login chatgpt";

    /// <param name="settings">The merged settings.</param>
    /// <param name="hasSignIn">
    ///     Whether a resolved profile's ChatGPT sign-in is usable; true for a profile that needs
    ///     none. It reads credential files only.
    /// </param>
    /// <param name="choice">The chosen profile, or null when no candidate is usable.</param>
    /// <param name="error">When no candidate is usable, the one line that says what each needs; otherwise null.</param>
    /// <returns>Whether a candidate is usable.</returns>
    public static bool TryChoose(Settings settings, Func<Profile, bool> hasSignIn, [NotNullWhen(true)] out Choice? choice, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(hasSignIn);

        var needs = new List<string>();
        string? reason = null;
        foreach (var candidate in BuiltInProfiles.StartCandidates)
        {
            if (settings.Profiles == null || !settings.Profiles.ContainsKey(candidate))
            {
                continue;
            }

            var name = ProfileResolver.CanonicalProfileName(settings, candidate);
            string need;
            try
            {
                var resolved = ProfileResolver.ResolveProfile(settings, name);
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
        error = $"no model profile is usable: {string.Join("; ", needs)}; set one, or choose a profile with --profile or defaultProfile";

        return false;
    }

    /// <summary>
    ///     The note that says why <paramref name="name" /> was chosen: <paramref name="reason" />, why the first unusable
    ///     candidate before it was not; null when there was none.
    /// </summary>
    private static string? StartNote(string? reason, string name)
    {
        return reason == null ? null : $"note: no profile chosen and {reason}; using '{DisplayText.Safe(name)}'";
    }

    /// <summary>The chosen profile: its settings key, the resolved profile and the note for the session log (null for the default).</summary>
    public sealed record Choice(string Name, Profile Profile, string? Note);
}