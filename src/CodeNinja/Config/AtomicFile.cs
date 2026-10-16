using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace CodeNinja.Config;

/// <summary>
///     The temporary-file-then-publish steps of the settings writers: a temporary file is written beside the target
///     and flushed, then published in one step, either renamed over the target or linked to a name that must still be
///     free. <c>Prompts</c> keeps its own copy, since it may reference no component, not even <c>Config</c>.
/// </summary>
public static partial class AtomicFile
{
    private const int _Eexist = 17; // Linux and macOS.

    /// <summary>UTF-8 without a byte order mark, the encoding the settings files are written in.</summary>
    public static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>The exceptions a file-system call fails with, which callers turn into messages instead of crashes.</summary>
    public static bool IsFileSystemFailure(Exception ex)
    {
        return ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException;
    }

    /// <summary>A fresh temporary file name beside <paramref name="target" />: <c>.&lt;name&gt;.&lt;guid&gt;.tmp</c>.</summary>
    public static string TempPathBeside(string target)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(target))!;

        return Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
    }

    /// <summary>
    ///     Creates <paramref name="path" />, which must not exist, with <paramref name="bytes" />, flushed to disk;
    ///     <paramref name="ownerOnly" /> creates it readable and writable by the owner alone (on Unix).
    /// </summary>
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

    /// <summary>Renames <paramref name="temp" /> over <paramref name="target" />, giving it the target's Unix file mode first.</summary>
    public static void Replace(string temp, string target)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(target))
        {
            File.SetUnixFileMode(temp, File.GetUnixFileMode(target));
        }

        File.Move(temp, target, overwrite: true);
    }

    /// <summary>
    ///     Publishes the finished temporary file at <paramref name="target" /> without ever overwriting: a hard link fails
    ///     when anything has the name, and the content is complete from the first instant. Where hard links are unavailable
    ///     (the file system, Windows, a missing entry point), <see cref="File.Move(string, string, bool)" /> without
    ///     overwrite stands in. The temporary file stays; the caller deletes it.
    /// </summary>
    /// <returns>False when a file appeared at the target, which is kept.</returns>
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

    /// <summary>The hard-link step of <see cref="PublishNew" />.</summary>
    /// <returns>
    ///     True when the link was made; false when a file already has the target's name, which is kept; null when hard
    ///     links are unavailable or the link failed otherwise, so a move stands in.
    /// </returns>
    /// <exception cref="IOException">A folder has the target's name.</exception>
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

    /// <summary>Deletes <paramref name="path" /> if it is there; a file-system failure is ignored.</summary>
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
