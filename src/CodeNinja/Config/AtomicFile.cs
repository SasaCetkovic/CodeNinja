using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace CodeNinja.Config;

// Prompts keeps its own copy because it cannot reference Config.
public static partial class AtomicFile
{
    private const int _Eexist = 17; // Linux and macOS.

    public static readonly UTF8Encoding Utf8NoBom = new(false);

    public static bool IsFileSystemFailure(Exception ex)
    {
        return ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException;
    }

    public static string TempPathBeside(string target)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(target))!;

        return Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
    }

    public static void WriteNew(string path, ReadOnlySpan<byte> bytes, bool ownerOnly = false)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (ownerOnly && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        stream.Write(bytes);
        stream.Flush(true);
    }

    public static void Replace(string temp, string target)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(target))
        {
            File.SetUnixFileMode(temp, File.GetUnixFileMode(target));
        }

        File.Move(temp, target, overwrite: true);
    }

    // A hard link exposes only complete content and cannot overwrite a concurrent writer's file.
    // The caller must still clean up the temporary name after a successful link.
    public static bool PublishNew(string temp, string target)
    {
        if (!OperatingSystem.IsWindows() && PublishByLink(temp, target) is { } linked)
        {
            return linked;
        }

        try
        {
            File.Move(temp, target, overwrite: false);

            return true;
        }
        catch (IOException) when (File.Exists(target))
        {
            return false;
        }
    }

    // Only null permits a move fallback. False means another file already owns the name.
    private static bool? PublishByLink(string temp, string target)
    {
        try
        {
            if (Link(temp, target) == 0)
            {
                return true;
            }

            if (Marshal.GetLastPInvokeError() == _Eexist)
            {
                return Directory.Exists(target) ? throw new IOException("a folder is at that path") : false;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }

        return null;
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
        }
    }

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string oldPath, string newPath);
}
