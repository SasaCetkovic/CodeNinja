namespace CodeNinja.Config;

/// <summary>
///     The two places a ChatGPT sign-in can live (FR32, NFR23): CodeNinja's own credentials file under the XDG state folder,
///     and the Codex CLI's folder, whose <c>auth.json</c> CodeNinja only ever reads.
/// </summary>
public static class AuthPaths
{
    /// <summary>
    ///     <c>$XDG_STATE_HOME/codeninja/auth.json</c>, or <c>~/.local/state/codeninja/auth.json</c> when
    ///     <c>XDG_STATE_HOME</c> is unset, blank or not an absolute path (the XDG spec says a relative value is ignored, and
    ///     it would otherwise put tokens under the current folder, often a project). Credentials belong in state, not
    ///     config, because config folders are often synced into dotfiles repositories.
    /// </summary>
    /// <param name="xdgStateHome">Overrides the <c>XDG_STATE_HOME</c> variable when not null.</param>
    /// <param name="home">Overrides the user's home folder when not null.</param>
    public static string CodeNinjaAuthFile(string? xdgStateHome = null, string? home = null)
    {
        var stateHome = xdgStateHome ?? Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrWhiteSpace(stateHome) || !Path.IsPathFullyQualified(stateHome))
        {
            stateHome = Path.Combine(UserHome(home), ".local", "state");
        }

        return Path.Combine(stateHome, "codeninja", "auth.json");
    }

    /// <summary>
    ///     The Codex CLI's folder: a non-blank <c>CODEX_HOME</c>, otherwise <c>~/.codex</c>. Its <c>auth.json</c> and
    ///     <c>config.toml</c> are opened read-only.
    /// </summary>
    /// <param name="codexHome">Overrides the <c>CODEX_HOME</c> variable when not null.</param>
    /// <param name="home">Overrides the user's home folder when not null.</param>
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