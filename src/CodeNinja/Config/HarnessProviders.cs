namespace CodeNinja.Config;

/// <summary>
///     The harness providers: agent CLIs that run a <c>sub</c> profile's child non-interactively, with their own tools,
///     models and sign-in. They are built in, since runner selection is code; every other provider a profile names is a
///     definition under <c>providers.&lt;name&gt;</c> (<see cref="ProviderDefinition" />). Names match exactly. They are
///     spelled here, since Config may not reference Agents.
/// </summary>
public static class HarnessProviders
{
    public const string Claude = "claude";
    public const string Agy = "agy";
    public const string Codex = "codex";
    public const string Opencode = "opencode";

    /// <summary>The harness names, in this order.</summary>
    public static IReadOnlyList<string> Names { get; } = [Claude, Agy, Codex, Opencode];

    /// <summary>Whether <paramref name="name" /> names a harness CLI, matched exactly.</summary>
    public static bool IsHarness(string? name)
    {
        return name is not null && Names.Contains(name, StringComparer.Ordinal);
    }
}
