using CodeNinja.Config;

namespace CodeNinja.Tests;

/// <summary>Profile lookups for tests: a settings profile by name, and the shipped profiles.</summary>
internal static class TestProfiles
{
    /// <summary>The profile named <paramref name="name" /> in <paramref name="settings" />, ignoring case; throws when there is none.</summary>
    public static Profile ProfileNamed(this Settings settings, string name) =>
        ProfileResolver.Find(settings, name) ?? throw new KeyNotFoundException($"no profile '{name}'");

    /// <summary>The shipped profile named <paramref name="name" /> (<see cref="DefaultProfiles" />).</summary>
    public static Profile Shipped(string name) => DefaultProfiles.Load().Single(p => p.Name == name);

    /// <summary>The settings with only the shipped profiles, as a seeded user settings file holds them.</summary>
    public static Settings ShippedSettings() => new(Profiles: [.. DefaultProfiles.Load()]);
}
