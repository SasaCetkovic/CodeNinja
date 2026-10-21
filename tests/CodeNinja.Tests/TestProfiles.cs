using CodeNinja.Config;

namespace CodeNinja.Tests;

/// <summary>Profile lookups for tests: a settings profile by name, and the shipped profiles.</summary>
internal static class TestProfiles
{
    /// <summary>The profile named <paramref name="name" /> in <paramref name="settings" />, ignoring case; throws when there is none.</summary>
    public static Profile ProfileNamed(this Settings settings, string name) =>
        ProfileResolver.Find(settings, name) ?? throw new KeyNotFoundException($"no profile '{name}'");

    /// <summary>
    /// The shipped profile named <paramref name="name" /> (<see cref="DefaultProfiles" />), with its shipped provider
    /// definition's endpoint, key reference, protocol and sign-in filled in (no <c>${VAR}</c> expanded), so it works in
    /// settings that define no providers.
    /// </summary>
    public static Profile Shipped(string name) =>
        ProfileResolver.WithProviderDefaults(DefaultSettings.Get(), DefaultProfiles.Load().Single(p => p.Name == name));

    /// <summary>The settings with only the shipped profiles and provider definitions, as a seeded user settings file resolves them.</summary>
    public static Settings ShippedSettings() => new(Profiles: [.. DefaultProfiles.Load()], Providers: DefaultProviders.Load());
}
