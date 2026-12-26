using System.Security.Cryptography;
using System.Text;

namespace CodeNinja.Config;

/// <summary>Trust belongs to one physical directory, never a Git common dir, repository URL or parent grant.</summary>
internal static class ProjectTrust
{
    // Resolve every component: resolving only the leaf lets a replaced parent link carry a grant to another root.
    // Also handle not-yet-created state directories, but fail closed on unsupported reparse points.
    public static string Canonical(string path) => Canonical(path, excludedRoot: null);

    private static string Canonical(string path, string? excludedRoot)
    {
        var full = Path.GetFullPath(path);
        var links = 0;
        while (true)
        {
            // An apparently external store reached through a link in the checkout is still under
            // project control. Check before following links, including each new path after a link.
            if (excludedRoot is not null && ProjectPaths.TryRelative(excludedRoot, full) is not null)
            {
                throw new IOException("User storage must be outside the project. Use a private directory.");
            }

            var current = Path.GetPathRoot(full)!;
            var parts = full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var restart = false;
            for (var i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                FileSystemInfo entry = File.Exists(current) ? new FileInfo(current) : new DirectoryInfo(current);
                var attributes = entry.Attributes;
                if (!attributes.HasFlag(FileAttributes.ReparsePoint) || (int)attributes == -1 && entry.LinkTarget is null)
                {
                    continue;
                }

                if (++links > 40 || entry.ResolveLinkTarget(returnFinalTarget: excludedRoot is null) is not { } target)
                {
                    throw new IOException("Cannot resolve project or state directory links.");
                }

                full = Path.Combine([target.FullName, .. parts[(i + 1)..]]);
                restart = true;
                break;
            }

            if (!restart)
            {
                return current;
            }
        }
    }

    // A user layer underneath this checkout would let it supply the supposedly trusted user
    // settings or create a synthetic resume. Verify before seeding, opening or merging anything.
    public static void CheckRestrictedStorage(string projectRoot)
    {
        var root = Canonical(projectRoot);
        string?[] paths =
        [
            SettingsLoader.ResolveUserConfigPath(), PromptPaths.UserDirectory(),
            SessionPaths.GetSessionFolder(projectRoot) + ".restricted",
            AuthPaths.CodeNinjaAuthFile(), AuthPaths.CodexHome()
        ];
        foreach (var path in paths)
        {
            if (path is null) continue;
            try
            {
                if (!Path.IsPathFullyQualified(path)) throw new IOException("User paths must be absolute.");
                Canonical(path, root);
            }
            catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException)
            {
                throw new SettingsValidationException(path, "trust",
                    "Restricted startup requires private user configuration, credentials and state outside the project");
            }
        }
    }

    private static string GrantPath(string root)
    {
        var state = Path.GetDirectoryName(SessionPaths.GetSessionsRoot())!;
        if (!Path.IsPathFullyQualified(state))
        {
            throw new IOException("Trust needs an absolute user state directory.");
        }

        var folder = Canonical(Path.Combine(state, "trust"), root);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(root));
        return Path.Combine(folder, Convert.ToHexStringLower(hash));
    }

    public static bool IsGranted(string path) => IsGranted(path, requireIdentity: false);

    // Persisted additional directories must still name their original physical locations. A
    // different (even separately trusted) link target cannot authorize the old transcript.
    public static bool IsGrantedIdentity(string path) => IsGranted(path, requireIdentity: true);

    private static bool IsGranted(string path, bool requireIdentity)
    {
        try
        {
            var root = Canonical(path);
            if (requireIdentity && root != path) return false;
            var file = new FileInfo(GrantPath(root));
            return file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                   file.Length == Encoding.UTF8.GetByteCount(root) && File.ReadAllText(file.FullName) == root;
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            return false;
        }
    }

    public static void Set(string path, bool trusted)
    {
        var root = Canonical(path);
        var file = GrantPath(root);
        if (!trusted)
        {
            File.Delete(file);
            return;
        }

        if (!Directory.Exists(root))
        {
            throw new IOException("Cannot trust a directory that does not exist.");
        }

        var folder = Path.GetDirectoryName(file)!;
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var temp = AtomicFile.TempPathBeside(file);
        try
        {
            AtomicFile.WriteNew(temp, Encoding.UTF8.GetBytes(root), ownerOnly: true);
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
