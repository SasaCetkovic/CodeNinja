namespace CodeNinja.Session;

/// <summary>
///     How the operator log file is opened on disk, shared by <see cref="FileLogOptions" />, which probes the path when
///     the settings are applied, and <see cref="FileLogProvider" />, which writes to it, so the probe and the real open
///     behave the same: the missing folders are created first, on Unix each the owner's alone (<c>0700</c>), and a new file
///     is readable and writable by its owner only (<c>0600</c>); an existing file keeps its mode.
/// </summary>
internal static class FileLogFile
{
    internal const UnixFileMode FileMode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    internal const UnixFileMode FolderMode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode _OthersMask = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                                             | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>Opens <paramref name="path" /> for writing, shared with other writers and readers, creating it and its folders.</summary>
    /// <exception cref="IOException">A folder or the file cannot be created or opened.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder or the file is not writable.</exception>
    internal static FileStream Open(string path)
    {
        CreateFolders(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = FileMode0600;
        }

        return new FileStream(path, options);
    }

    /// <summary>
    ///     The mode of the existing file at <paramref name="path" /> when a group or other bit is set, as <c>0644</c>; null
    ///     when only its owner can read it, on Windows, or when the mode cannot be read.
    /// </summary>
    internal static string? ModeReadableByOthers(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var mode = File.GetUnixFileMode(path);

            return (mode & _OthersMask) == 0 ? null : Convert.ToString((int)mode & 0xFFF, 8).PadLeft(4, '0');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Creates the missing folders of <paramref name="folder" />; on Unix each is the owner's alone.</summary>
    private static void CreateFolders(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);

            return;
        }

        var missing = new Stack<string>();
        for (var current = folder; !string.IsNullOrEmpty(current) && !Directory.Exists(current); current = Path.GetDirectoryName(current))
        {
            missing.Push(current);
        }

        // Directory.CreateDirectory(path, mode) gives only the last folder the mode, so each is created on its own.
        while (missing.TryPop(out var created))
        {
            Directory.CreateDirectory(created, FolderMode0700);
        }
    }
}
