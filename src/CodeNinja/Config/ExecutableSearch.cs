namespace CodeNinja.Config;

/// <summary>
///     Finds an executable on <c>PATH</c>: the external runners' binaries (Agents), the language servers (Lsp) and the
///     programs CodeNinja itself starts (<see cref="ExecutablePaths" />).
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
        var extensions = tryPathExtensions && OperatingSystem.IsWindows()
            ? PathExtensions(Environment.GetEnvironmentVariable("PATHEXT"))
            : [];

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
        return FindOnPath(name, path, extensions, static _ => true);
    }

    /// <summary>
    ///     <see cref="FindOnPath(string, string?, IReadOnlyList{string})" />, skipping each executable candidate
    ///     <paramref name="accept" /> rejects, so the search goes on to the next candidate and folder.
    /// </summary>
    internal static string? FindOnPath(string name, string? path, IReadOnlyList<string> extensions, Func<string, bool> accept)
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

            if (FindInFolder(folder, name, extensions, accept) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    ///     The first of the <see cref="Candidates" /> in <paramref name="folder" /> that may run and <paramref name="accept" />
    ///     takes; null when none.
    /// </summary>
    internal static string? FindInFolder(string folder, string name, IReadOnlyList<string> extensions, Func<string, bool> accept)
    {
        try
        {
            return Candidates(folder, name, extensions).FirstOrDefault(candidate => IsExecutableFile(candidate) && accept(candidate));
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

    /// <summary>The extensions a <c>PATHEXT</c> <paramref name="value" /> lists; <c>.COM;.EXE;.BAT;.CMD</c> when blank.</summary>
    internal static string[] PathExtensions(string? value)
    {
        return (string.IsNullOrWhiteSpace(value) ? ".COM;.EXE;.BAT;.CMD" : value)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
