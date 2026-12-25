namespace CodeNinja.Config;

public static class AuthPaths
{
    // Config folders are often synced into dotfiles repositories. A relative XDG_STATE_HOME
    // would put tokens in the working directory, often a project, and violates the XDG spec.
    public static string CodeNinjaAuthFile(string? xdgStateHome = null, string? home = null)
    {
        var stateHome = xdgStateHome ?? Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrWhiteSpace(stateHome) || !Path.IsPathFullyQualified(stateHome))
        {
            stateHome = Path.Combine(UserHome(home), ".local", "state");
        }

        return Path.Combine(stateHome, "codeninja", "auth.json");
    }

    // Codex owns auth.json and config.toml here. Keep both read-only.
    public static string CodexHome(string? codexHome = null, string? home = null)
    {
        var folder = codexHome ?? Environment.GetEnvironmentVariable("CODEX_HOME");

        return string.IsNullOrWhiteSpace(folder) ? Path.Combine(UserHome(home), ".codex") : folder;
    }

    private static string UserHome(string? home)
    {
        return home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }
}