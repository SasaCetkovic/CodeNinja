using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace CodeNinja.Utilities;

public static class PrivateRuntimeFolder
{
    private const UnixFileMode _OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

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
            // Anyone can pre-create /tmp/codeninja-<uid>. Don't trust the name alone.
            Check(parent);
        }

        // macOS allows only 103 bytes for the entire socket path.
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

    private static bool UsesRuntimeDir(Func<string, string?> environment)
    {
        return environment("XDG_RUNTIME_DIR") is { Length: > 0 } runtime && Path.IsPathRooted(runtime);
    }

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

    // Another user could have created the directory first. With mode 0700 only its owner can write the socket.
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
