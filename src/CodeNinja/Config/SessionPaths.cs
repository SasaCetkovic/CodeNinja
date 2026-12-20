using System.Security.Cryptography;
using System.Text;

namespace CodeNinja.Config;

/// <summary>
///     Resolves where session data for a project lives:
///     <c>&lt;$XDG_STATE_HOME or ~/.local/state&gt;/codeninja/sessions/&lt;sanitized project root&gt;-&lt;hash12&gt;</c>,
///     and where the worktrees <c>--worktree</c> manages for a repository live:
///     <c>&lt;$XDG_STATE_HOME or ~/.local/state&gt;/codeninja/worktrees/&lt;sanitized common dir&gt;-&lt;hash12&gt;/&lt;name&gt;</c>.
///     <c>~/.local/state</c> is used when <c>XDG_STATE_HOME</c> is unset, blank or not an absolute path (the XDG spec says
///     a relative value is ignored, and it would otherwise put session files under the current folder), the same rule as
///     <see cref="AuthPaths.CodeNinjaAuthFile" />.
///     The hash suffix keeps distinct roots that sanitize to the same string in separate folders.
/// </summary>
public static class SessionPaths
{
    /// <summary>Root directory holding all CodeNinja session folders under the state home.</summary>
    public static string GetSessionsRoot(string? xdgStateHome = null, string? home = null)
    {
        return Path.Combine(StateHome(xdgStateHome, home), "codeninja", "sessions");
    }

    /// <summary>Root directory holding all CodeNinja-managed worktrees under the state home.</summary>
    public static string GetWorktreesRoot(string? xdgStateHome = null, string? home = null)
    {
        return Path.Combine(StateHome(xdgStateHome, home), "codeninja", "worktrees");
    }

    public static string GetSessionFolder(string projectRoot, string? xdgStateHome = null, string? home = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);

        return Path.Combine(GetSessionsRoot(xdgStateHome, home), FolderKey(projectRoot));
    }

    /// <summary>
    ///     The path of the worktree named <paramref name="name" /> that <c>--worktree</c> manages for the repository whose
    ///     git common directory is <paramref name="commonDir" />: keyed by the common directory with the session folder's
    ///     rule, so every checkout of one repository shares the same worktrees.
    /// </summary>
    public static string GetWorktreeFolder(string commonDir, string name, string? xdgStateHome = null, string? home = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commonDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return Path.Combine(GetWorktreesRoot(xdgStateHome, home), FolderKey(commonDir), name);
    }

    /// <summary>
    ///     <paramref name="xdgStateHome" /> (else <c>XDG_STATE_HOME</c>) when it is an absolute path, else
    ///     <c>&lt;home&gt;/.local/state</c>.
    /// </summary>
    private static string StateHome(string? xdgStateHome, string? home)
    {
        var stateHome = xdgStateHome ?? Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (!string.IsNullOrWhiteSpace(stateHome) && Path.IsPathFullyQualified(stateHome))
        {
            return stateHome;
        }

        var userHome = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.Combine(userHome, ".local", "state");
    }

    /// <summary>
    ///     Builds the folder name for a path (a project root, or a repository's common dir). The path is canonicalized
    ///     (<see cref="Path.GetFullPath(string)" /> with any trailing separator trimmed); every character of
    ///     the canonical path that is not an ASCII letter or digit is replaced with '-', and '-' plus the
    ///     first 12 lowercase hex characters of the SHA-256 of the canonical path's UTF-8 bytes is appended.
    ///     The result contains only <c>[A-Za-z0-9-]</c> and is stable across processes and machines.
    /// </summary>
    private static string FolderKey(string path)
    {
        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        var hash12 = Convert.ToHexStringLower(digest)[..12];

        var chars = canonical.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(chars[i]))
            {
                chars[i] = '-';
            }
        }

        return new string(chars) + "-" + hash12;
    }
}
