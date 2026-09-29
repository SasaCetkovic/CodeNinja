namespace CodeNinja.Config;

/// <summary>
/// Resolves where session data for a project lives (AD-13):
/// <c>&lt;$XDG_STATE_HOME or ~/.local/state&gt;/codeninja/sessions/&lt;sanitized project root&gt;</c>.
/// </summary>
public static class SessionPaths
{
    public static string GetSessionFolder(string projectRoot, string? xdgStateHome = null, string? home = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);

        string? stateHome = xdgStateHome ?? Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrWhiteSpace(stateHome))
        {
            string userHome = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            stateHome = Path.Combine(userHome, ".local", "state");
        }

        return Path.Combine(stateHome, "codeninja", "sessions", SanitizeProjectRoot(projectRoot));
    }

    /// <summary>
    /// Replaces every character that is not an ASCII letter or digit with '-'.
    /// </summary>
    public static string SanitizeProjectRoot(string projectRoot)
    {
        var chars = projectRoot.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(chars[i]))
            {
                chars[i] = '-';
            }
        }
        return new string(chars);
    }
}
