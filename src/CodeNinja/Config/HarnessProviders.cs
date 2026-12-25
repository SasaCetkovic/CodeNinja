namespace CodeNinja.Config;

// Runner selection is built in, and Config cannot reference Agents to discover the CLI names.
public static class HarnessProviders
{
    public const string Claude = "claude";
    public const string Agy = "agy";
    public const string Codex = "codex";
    public const string Opencode = "opencode";

    public static IReadOnlyList<string> Names { get; } = [Claude, Agy, Codex, Opencode];

    public static bool IsHarness(string? name)
    {
        return name is not null && Names.Contains(name, StringComparer.Ordinal);
    }
}
