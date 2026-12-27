using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodeNinja.Config;

/// <summary>Trust belongs to one physical directory, never a Git common dir, repository URL or parent grant.</summary>
internal static partial class ProjectTrust
{
    private static readonly UTF8Encoding _strictUtf8 = new(false, true);

    // Resolve every component: resolving only the leaf lets a replaced parent link carry a grant to another root.
    // Also handle not-yet-created state directories, but fail closed on unsupported reparse points.
    public static string Canonical(string path) => Canonical(path, excludedRoot: null);

    internal static string Canonical(string path, string? excludedRoot)
    {
        var full = Path.GetFullPath(path);
        var links = 0;
        while (true)
        {
            // An apparently external store reached through a link in the checkout is still under
            // project control. Check the original path, each link's physical parent and the result.
            CheckOutside(full);
            var current = Path.GetPathRoot(full)!;
            var parts = full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var restart = false;
            for (var i = 0; i < parts.Length; i++)
            {
                var parent = current;
                current = Path.Combine(parent, parts[i]);
                FileSystemInfo entry = File.Exists(current) ? new FileInfo(current) : new DirectoryInfo(current);
                var attributes = entry.Attributes;
                if (!attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if ((int)attributes == -1 && entry.LinkTarget is null)
                {
                    // Preserve prospective names only below the last verified existing ancestor.
                    return CheckOutside(Path.Combine([ExistingName(parent), .. parts[i..]]));
                }

                if (excludedRoot is not null) CheckOutside(ExistingName(parent));
                if (++links > 40 || LinkName(entry, parent, checkStorage: excludedRoot is not null) is not { } target)
                {
                    throw new IOException("Cannot resolve project or state directory links.");
                }

                full = Path.Combine([target, .. parts[(i + 1)..]]);
                restart = true;
                break;
            }

            if (!restart) return CheckOutside(ExistingName(current));
        }

        string CheckOutside(string candidate)
        {
            if (excludedRoot is not null && ProjectPaths.TryRelative(excludedRoot, candidate) is not null)
            {
                throw new IOException("User storage must be outside the project. Use a private directory.");
            }
            return candidate;
        }
    }

    private static string? LinkName(FileSystemInfo entry, string parent, bool checkStorage)
    {
        if (!checkStorage || OperatingSystem.IsWindows())
            return entry.ResolveLinkTarget(returnFinalTarget: !checkStorage)?.FullName;

        // Unix follows links before applying '..'. FullName would erase a component that may
        // itself be a link, skipping its containment check and potentially naming a different
        // state directory. Only leading parent steps are safe: we already walked that parent.
        if (entry.LinkTarget is not { } raw || raw.Split('/').SkipWhile(part => part is "" or "." or "..").Contains(".."))
            return null;
        return Path.GetFullPath(raw, parent);
    }

    // Ask the filesystem for the spelling of an existing name. Case folding (even on Windows)
    // would merge distinct checkouts on case-sensitive directories or volumes. Never fall back
    // to the caller's spelling if the filesystem cannot supply a stable name.
    private static string ExistingName(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            // Metadata only; FILE_FLAG_BACKUP_SEMANTICS also opens directories.
            using var handle = OpenWindows(path, 0, 7, 0, 3, 0x02000000, 0);
            if (handle.IsInvalid) throw NameError();
            Span<char> buffer = stackalloc char[512];
            var length = FinalPath(handle, buffer, buffer.Length, 0);
            if (length > buffer.Length)
            {
                buffer = new char[length];
                length = FinalPath(handle, buffer, buffer.Length, 0);
            }
            if (length <= 0 || length >= buffer.Length) throw NameError();
            var name = new string(buffer[..length]);
            // Dropping the extended prefix must not reinterpret a different NTFS directory as
            // a DOS alias (e.g. "project." becomes "project" on an ordinary Win32 open).
            if (name.EndsWith('.') || name.EndsWith(' ') || name.Contains(".\\") || name.Contains(" \\"))
            {
                throw new IOException("Physical path contains a name ending with a dot or space.");
            }
            if (name.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + name[8..];
            if (name.StartsWith(@"\\?\", StringComparison.Ordinal) && name.Length >= 7 && name[5] == ':' && name[6] == '\\')
            {
                return name[4..];
            }
            throw new IOException("Cannot represent physical path as a DOS or UNC name.");
        }

        Span<byte> bytes = stackalloc byte[4096];
        if (OperatingSystem.IsMacOS())
        {
            // Darwin realpath resolves on-disk case and Unicode spelling, unlike Linux realpath.
            if (RealPath(path, bytes) == 0) throw NameError();
            return _strictUtf8.GetString(bytes[..bytes.IndexOf((byte)0)]);
        }
        if (OperatingSystem.IsLinux())
        {
            // O_PATH | O_CLOEXEC: no data access or blocking open, even for special files.
            using var handle = OpenLinux(path, 0x280000);
            if (handle.IsInvalid) throw NameError();
            var count = ReadLink($"/proc/self/fd/{handle.DangerousGetHandle()}", bytes, bytes.Length);
            if (count <= 0 || count >= bytes.Length || bytes[0] != '/') throw NameError();
            return _strictUtf8.GetString(bytes[..(int)count]);
        }
        throw new PlatformNotSupportedException("Cannot establish physical path identity on this platform.");

        static IOException NameError() => new($"Cannot establish physical path (OS error {Marshal.GetLastPInvokeError()}).");
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle OpenWindows(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int FinalPath(SafeFileHandle handle, Span<char> path, int size, uint flags);
    [LibraryImport("libc", EntryPoint = "realpath", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint RealPath(string path, Span<byte> output);
    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial SafeFileHandle OpenLinux(string path, int flags);
    [LibraryImport("libc", EntryPoint = "readlink", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ReadLink(string path, Span<byte> output, nint size);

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
        var hash = SHA256.HashData(_strictUtf8.GetBytes(root));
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
            if (requireIdentity && root != path || !Directory.Exists(root)) return false;
            var file = new FileInfo(GrantPath(root));
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                file.Length != _strictUtf8.GetByteCount(root)) return false;

            // No BOM detection, replacement decoding or unbounded reads if the file changes.
            var expected = _strictUtf8.GetBytes(root);
            var bytes = new byte[expected.Length];
            using var stream = file.OpenRead();
            stream.ReadExactly(bytes);
            return stream.ReadByte() == -1 && bytes.AsSpan().SequenceEqual(expected);
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException)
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
            AtomicFile.WriteNew(temp, _strictUtf8.GetBytes(root), ownerOnly: true);
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
