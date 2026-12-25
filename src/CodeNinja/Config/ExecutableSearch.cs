namespace CodeNinja.Config;

public static class ExecutableSearch
{
    public static string? FindOnPath(string name, bool tryPathExtensions = false)
    {
        var extensions = tryPathExtensions && OperatingSystem.IsWindows()
            ? PathExtensions(Environment.GetEnvironmentVariable("PATHEXT"))
            : [];

        return FindOnPath(name, Environment.GetEnvironmentVariable("PATH"), extensions);
    }

    internal static string? FindOnPath(string name, string? path, IReadOnlyList<string> extensions)
    {
        return FindOnPath(name, path, extensions, static _ => true);
    }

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

    internal static string? FindInFolder(string folder, string name, IReadOnlyList<string> extensions, Func<string, bool> accept)
    {
        try
        {
            return Candidates(folder, name, extensions).FirstOrDefault(candidate => IsExecutableFile(candidate) && accept(candidate));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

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
        // Match cmd.exe so npm's extensionless shell shim cannot take precedence over tsc.cmd.
        if (extensions.Count == 0 || Path.HasExtension(name))
        {
            yield return Path.Combine(folder, name);
        }

        foreach (var extension in extensions)
        {
            yield return Path.Combine(folder, name + extension);
        }
    }

    internal static string[] PathExtensions(string? value)
    {
        return (string.IsNullOrWhiteSpace(value) ? ".COM;.EXE;.BAT;.CMD" : value)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
