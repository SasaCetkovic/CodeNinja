using System.Security.Cryptography;
using System.Text;

namespace CodeNinja.Config;

/// <summary>
/// Resolves where session data for a project lives (AD-13):
/// <c>&lt;$XDG_STATE_HOME or ~/.local/state&gt;/codeninja/sessions/&lt;sanitized project root&gt;-&lt;hash12&gt;</c>.
/// <c>~/.local/state</c> is used when <c>XDG_STATE_HOME</c> is unset, blank or not an absolute path (the XDG spec says
/// a relative value is ignored, and it would otherwise put session files under the current folder), the same rule as
/// <see cref="AuthPaths.CodeNinjaAuthFile"/>.
/// The hash suffix keeps distinct roots that sanitize to the same string in separate folders.
/// </summary>
public static class SessionPaths
{
    public static string GetSessionFolder(string projectRoot, string? xdgStateHome = null, string? home = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);

        string? stateHome = xdgStateHome ?? Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrWhiteSpace(stateHome) || !Path.IsPathFullyQualified(stateHome))
        {
            string userHome = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            stateHome = Path.Combine(userHome, ".local", "state");
        }

        return Path.Combine(stateHome, "codeninja", "sessions", SanitizeProjectRoot(projectRoot));
    }

    /// <summary>
    /// Builds the session folder name for a project root. The root is canonicalized
    /// (<see cref="Path.GetFullPath(string)"/> with any trailing separator trimmed); every character of
    /// the canonical path that is not an ASCII letter or digit is replaced with '-', and '-' plus the
    /// first 12 lowercase hex characters of the SHA-256 of the canonical path's UTF-8 bytes is appended.
    /// The result contains only <c>[A-Za-z0-9-]</c> and is stable across processes and machines.
    /// </summary>
    public static string SanitizeProjectRoot(string projectRoot)
    {
        string canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        string hash12 = Convert.ToHexStringLower(digest)[..12];

        var chars = canonical.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(chars[i]))
            {
                chars[i] = '-';
            }
        }
        return new string(chars) + "-" + hash12;
    }
}
