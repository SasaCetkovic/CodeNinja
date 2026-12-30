using System.ComponentModel;

namespace CodeNinja.Config;

// Starting a program by bare name can search the current directory before PATH,
// letting an untrusted repository supply the executable.
public static class ExecutablePaths
{
    public const string Bash = "bash";
    public const string Zsh = "zsh";
    public const string Git = "git";
    public const string Ripgrep = "rg";
    public const string Pwsh = "pwsh";

    // Win32 ERROR_FILE_NOT_FOUND and Unix ENOENT share this value.
    private const int _FileNotFound = 2;

    private static readonly Lazy<string?> _git = new(() => Resolve(Git, ProcessLookup()));
    private static readonly Lazy<string?> _bash = new(() => Resolve(Bash, ProcessLookup(), () => _git.Value));
    private static readonly Lazy<string?> _zsh = new(() => Resolve(Zsh, ProcessLookup()));
    private static readonly Lazy<string?> _ripgrep = new(() => Resolve(Ripgrep, ProcessLookup()));
    private static readonly Lazy<string?> _pwsh = new(() => Resolve(Pwsh, ProcessLookup()));

    private static Lookup ProcessLookup()
    {
        return Lookup.Current(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable);
    }

    public static string? Find(string name)
    {
        return name switch
        {
            Bash => _bash.Value,
            Zsh => _zsh.Value,
            Git => _git.Value,
            Ripgrep => _ripgrep.Value,
            Pwsh => _pwsh.Value,
            _ => throw new ArgumentException($"'{name}' is not a program CodeNinja resolves", nameof(name))
        };
    }

    public static string Require(string name)
    {
        return Find(name) ?? throw new Win32Exception(_FileNotFound, $"{name} was not found in a folder of PATH");
    }

    internal static string? Resolve(string name, Lookup lookup, Func<string?>? git = null)
    {
        if (name != Bash || !lookup.WindowsBash)
        {
            return ExecutableSearch.FindOnPath(name, lookup.Path, lookup.Extensions);
        }

        var gitPath = git is null ? Resolve(Git, lookup) : git();
        Func<string, bool> notWsl = candidate => !IsWslBash(candidate, lookup.SystemRoot);
        var gitBash = gitPath is not null && GitRoot(gitPath) is { } root
            ? ExecutableSearch.FindInFolder(Path.Combine(root, "bin"), Bash, lookup.Extensions, notWsl)
            : null;

        return gitBash ?? ExecutableSearch.FindOnPath(Bash, lookup.Path, lookup.Extensions, notWsl);
    }

    private static string? GitRoot(string git)
    {
        var folder = Path.GetDirectoryName(git);
        var parent = Path.GetDirectoryName(folder);

        if (parent is null)
        {
            return null;
        }

        if (IsNamed(folder, "cmd"))
        {
            return parent;
        }

        if (!IsNamed(folder, "bin"))
        {
            return null;
        }

        var parentName = Path.GetFileName(parent);

        return parentName.StartsWith("mingw", StringComparison.OrdinalIgnoreCase) || parentName.StartsWith("clang", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(parent)
            : parent;
    }

    private static bool IsNamed(string? folder, string name)
    {
        return string.Equals(Path.GetFileName(folder), name, StringComparison.OrdinalIgnoreCase);
    }

    // Both System32\bash.exe and the WindowsApps Store alias can launch WSL instead of Git Bash.
    private static bool IsWslBash(string bash, string? systemRoot)
    {
        try
        {
            var full = Path.GetFullPath(bash);
            var folders = Path.GetDirectoryName(full)?.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) ?? [];

            if (folders.Any(folder => string.Equals(folder, "WindowsApps", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (string.IsNullOrEmpty(systemRoot) || !Path.IsPathFullyQualified(systemRoot))
            {
                return false;
            }

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(systemRoot));

            return full.Length > root.Length
                   && full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                   && full[root.Length] == Path.DirectorySeparatorChar;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            // A path that cannot be normalized cannot be shown to be safe.
            return true;
        }
    }

    internal sealed record Lookup(string? Path, IReadOnlyList<string> Extensions, bool WindowsBash, string? SystemRoot)
    {
        public static Lookup Current(bool isWindows, Func<string, string?> environment)
        {
            var path = environment("PATH");

            if (!isWindows)
            {
                return new Lookup(path, [], WindowsBash: false, SystemRoot: null);
            }

            var systemRoot = environment("SystemRoot") is { Length: > 0 } variable
                ? variable
                : Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            return new Lookup(path, ExecutableSearch.PathExtensions(environment("PATHEXT")), WindowsBash: true, systemRoot);
        }
    }
}
