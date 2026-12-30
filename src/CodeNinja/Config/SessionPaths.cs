using System.Security.Cryptography;
using System.Text;

namespace CodeNinja.Config;

public static class SessionPaths
{
    public static string GetSessionsRoot(string? xdgStateHome = null, string? home = null)
    {
        return Path.Combine(StateHome(xdgStateHome, home), "codeninja", "sessions");
    }

    public static string GetWorktreesRoot(string? xdgStateHome = null, string? home = null)
    {
        return Path.Combine(StateHome(xdgStateHome, home), "codeninja", "worktrees");
    }

    public static string GetSessionFolder(string projectRoot, string? xdgStateHome = null, string? home = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);

        // A directory alias may be retargeted between runs. Its old transcript belongs to the
        // physical checkout, even outside Git. Keep prospective paths lexical until they exist.
        var identity = Directory.Exists(projectRoot) ? ProjectTrust.Canonical(projectRoot) : projectRoot;
        return GetSessionFolderForIdentity(identity, xdgStateHome, home);
    }

    // A former physical name must not follow a replacement link or acquire the new on-disk case after a rename.
    internal static string GetSessionFolderForIdentity(string identity, string? xdgStateHome = null, string? home = null) =>
        Path.Combine(GetSessionsRoot(xdgStateHome, home), FolderKey(identity));

    // Use Git's common directory so all checkouts of a repository share the same worktrees.
    public static string GetWorktreeFolder(string commonDir, string name, string? xdgStateHome = null, string? home = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commonDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return Path.Combine(GetWorktreesRoot(xdgStateHome, home), FolderKey(commonDir), name);
    }

    // XDG forbids relative paths, which would put state files in the working directory.
    private static string StateHome(string? xdgStateHome, string? home)
    {
        var stateHome = xdgStateHome ?? Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (!string.IsNullOrWhiteSpace(stateHome) && Path.IsPathFullyQualified(stateHome))
        {
            return stateHome;
        }

        var userHome = home ?? UserProfile.GetHome();

        return Path.Combine(userHome, ".local", "state");
    }

    // The hash suffix keeps distinct roots that sanitize to the same string in separate folders.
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
