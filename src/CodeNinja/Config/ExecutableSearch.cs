namespace CodeNinja.Config;

/// <summary>
///     Finds an executable on <c>PATH</c>: the external runners' binaries (Agents) and the language servers (Lsp).
/// </summary>
public static class ExecutableSearch
{
    /// <summary>
    ///     The full path of an executable file named <paramref name="name" /> in a folder of <c>PATH</c>; null when none.
    ///     With <paramref name="tryPathExtensions" /> on Windows, a folder is also searched for <paramref name="name" />
    ///     plus each <c>PATHEXT</c> extension (default <c>.COM;.EXE;.BAT;.CMD</c>), as the Windows shell does.
    /// </summary>
    public static string? FindOnPath(string name, bool tryPathExtensions = false)
    {
        var extensions = tryPathExtensions && OperatingSystem.IsWindows() ? PathExtensions() : [];

        return FindOnPath(name, Environment.GetEnvironmentVariable("PATH"), extensions);
    }

    /// <summary>
    ///     <see cref="FindOnPath(string, bool)" /> over <paramref name="path" />. Without <paramref name="extensions" />, a
    ///     name is tried as given. With them, a name without an extension is tried only with each one appended, as
    ///     <c>cmd.exe</c> does (so npm's extensionless shell shim beside <c>tsc.cmd</c> is never picked), and a name with an
    ///     extension is tried as given first.
    /// </summary>
    internal static string? FindOnPath(string name, string? path, IReadOnlyList<string> extensions)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        foreach (var folder in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            // A relative entry such as '.' would find a binary in whatever folder the process later starts in.
            if (!Path.IsPathFullyQualified(folder))
            {
                continue;
            }

            if (FindInFolder(folder, name, extensions) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>The first of the <see cref="Candidates" /> in <paramref name="folder" /> that may run; null when none.</summary>
    private static string? FindInFolder(string folder, string name, IReadOnlyList<string> extensions)
    {
        try
        {
            return Candidates(folder, name, extensions).FirstOrDefault(IsExecutableFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // An unreadable or malformed PATH entry is skipped.
            return null;
        }
    }

    /// <summary>Whether <paramref name="path" /> is a file that may run: on Unix, one with an execute bit set.</summary>
    public static bool IsExecutableFile(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        const UnixFileMode anyExecute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

        return (File.GetUnixFileMode(path) & anyExecute) != 0;
    }

    private static IEnumerable<string> Candidates(string folder, string name, IReadOnlyList<string> extensions)
    {
        if (extensions.Count == 0 || Path.HasExtension(name))
        {
            yield return Path.Combine(folder, name);
        }

        foreach (var extension in extensions)
        {
            yield return Path.Combine(folder, name + extension);
        }
    }

    private static string[] PathExtensions()
    {
        var value = Environment.GetEnvironmentVariable("PATHEXT");

        return (string.IsNullOrWhiteSpace(value) ? ".COM;.EXE;.BAT;.CMD" : value)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
