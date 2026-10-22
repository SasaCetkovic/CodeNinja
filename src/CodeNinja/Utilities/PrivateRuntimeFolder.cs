using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace CodeNinja.Utilities;

/// <summary>
///     A new folder that only this process's user may use, for a Unix socket whose whole path must stay short (macOS allows
///     103 bytes): <c>$TMPDIR/cn-&lt;8 hex&gt;/</c> on macOS; <c>$XDG_RUNTIME_DIR/cn-&lt;8 hex&gt;/</c>, else
///     <c>/tmp/codeninja-&lt;uid&gt;/cn-&lt;8 hex&gt;/</c>, on Linux. Each folder it creates gets mode <c>0700</c> and is
///     checked after creation: a folder, not a link, whose mode is exactly <c>0700</c>. Such a folder is writable only by
///     its owner, so a folder someone else made in its place fails the check or the first write into it.
/// </summary>
public static class PrivateRuntimeFolder
{
    private const UnixFileMode _OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Creates the folder and returns its path.</summary>
    /// <exception cref="IOException">The folder cannot be created, or fails the check.</exception>
    /// <exception cref="UnauthorizedAccessException">A parent folder is not writable.</exception>
    /// <exception cref="PlatformNotSupportedException">On Windows.</exception>
    public static string Create()
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Unix sockets in a private folder need macOS or Linux");
        }

        var macOS = OperatingSystem.IsMacOS();
        var parent = BaseFolder(macOS, Environment.GetEnvironmentVariable, Path.GetTempPath(), EffectiveUid);
        if (!Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent, _OwnerOnly);
            Check(parent);
        }
        else if (!macOS && !UsesRuntimeDir(Environment.GetEnvironmentVariable))
        {
            // /tmp/codeninja-<uid>/ is shared ground: it must be the owner's alone, as a folder this call made would be.
            Check(parent);
        }

        for (var attempt = 0; ; attempt++)
        {
            var folder = Path.Combine(parent, "cn-" + RandomNumberGenerator.GetHexString(8, lowercase: true));
            if (Directory.Exists(folder) || File.Exists(folder))
            {
                if (attempt < 8)
                {
                    continue;
                }

                throw new IOException($"cannot find a free folder name in {parent}");
            }

            Directory.CreateDirectory(folder, _OwnerOnly);
            Check(folder);

            return folder;
        }
    }

    /// <summary>
    ///     The folder the private folders go in: on macOS <paramref name="tempPath" /> (<c>$TMPDIR</c>, a folder of the
    ///     user's own); on Linux <c>XDG_RUNTIME_DIR</c> when it is an absolute path, else <c>/tmp/codeninja-&lt;uid&gt;</c>.
    /// </summary>
    internal static string BaseFolder(bool macOS, Func<string, string?> environment, string tempPath, Func<uint> effectiveUid)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(effectiveUid);
        if (macOS)
        {
            return Path.TrimEndingDirectorySeparator(tempPath);
        }

        return UsesRuntimeDir(environment)
            ? Path.TrimEndingDirectorySeparator(environment("XDG_RUNTIME_DIR")!)
            : "/tmp/codeninja-" + effectiveUid().ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Whether Linux's base folder is <c>XDG_RUNTIME_DIR</c>: it is set and an absolute path.</summary>
    private static bool UsesRuntimeDir(Func<string, string?> environment)
    {
        return environment("XDG_RUNTIME_DIR") is { Length: > 0 } runtime && Path.IsPathRooted(runtime);
    }

    /// <summary>Deletes <paramref name="folder" /> and what is in it; a failure leaves it.</summary>
    public static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Fails unless <paramref name="folder" /> is a folder, not a link, with mode <c>0700</c>.</summary>
    [UnsupportedOSPlatform("windows")]
    private static void Check(string folder)
    {
        var info = new DirectoryInfo(folder);
        if (!info.Exists || info.LinkTarget is not null)
        {
            throw new IOException($"{folder} is not a folder");
        }

        var mode = File.GetUnixFileMode(folder);
        if (mode != _OwnerOnly)
        {
            throw new IOException($"{folder} has mode {Convert.ToString((int)mode, 8).PadLeft(4, '0')}, not 0700");
        }
    }

    /// <summary>The process's effective user id on Linux, from <c>/proc/self/status</c>.</summary>
    private static uint EffectiveUid()
    {
        foreach (var line in File.ReadLines("/proc/self/status"))
        {
            // Uid: <real> <effective> <saved> <filesystem>
            if (line.StartsWith("Uid:", StringComparison.Ordinal) &&
                line[4..].Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries) is [_, var effective, ..] &&
                uint.TryParse(effective, NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
            {
                return uid;
            }
        }

        throw new IOException("cannot read the user id from /proc/self/status");
    }
}
