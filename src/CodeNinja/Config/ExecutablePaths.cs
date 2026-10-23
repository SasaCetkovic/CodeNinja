using System.ComponentModel;

namespace CodeNinja.Config;

/// <summary>
///     The absolute paths of the programs CodeNinja starts by name: <c>bash</c>, <c>git</c>, <c>rg</c> and <c>pwsh</c>.
///     Started by a bare name, a program would be looked up in CodeNinja's own folder and the current directory, normally
///     the project root, before <c>PATH</c> (and on Windows in System32 too), so an untrusted repository could plant one.
///     Here a name is found only in the fully qualified folders of <c>PATH</c> (<see cref="ExecutableSearch" />, with
///     <c>PATHEXT</c> on Windows), and each name is resolved once per process, on its first use. On Windows, bash is Git
///     for Windows' <c>bin\bash.exe</c> beside the git found, else another bash on <c>PATH</c>; one under
///     <c>%SystemRoot%</c> or in a <c>WindowsApps</c> folder, WSL's, is never used.
/// </summary>
public static class ExecutablePaths
{
    public const string Bash = "bash";
    public const string Git = "git";
    public const string Ripgrep = "rg";
    public const string Pwsh = "pwsh";

    /// <summary>The Win32 and errno code for a program that does not exist.</summary>
    private const int _FileNotFound = 2;

    private static readonly Lazy<string?> _git = new(() => Resolve(Git, ProcessLookup()));
    private static readonly Lazy<string?> _bash = new(() => Resolve(Bash, ProcessLookup(), () => _git.Value));
    private static readonly Lazy<string?> _ripgrep = new(() => Resolve(Ripgrep, ProcessLookup()));
    private static readonly Lazy<string?> _pwsh = new(() => Resolve(Pwsh, ProcessLookup()));

    private static Lookup ProcessLookup()
    {
        return Lookup.Current(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable);
    }

    /// <summary>The absolute path of <paramref name="name" />, one of this class's constants; null when it is not found.</summary>
    /// <exception cref="ArgumentException"><paramref name="name" /> is not one of the constants.</exception>
    public static string? Find(string name)
    {
        return name switch
        {
            Bash => _bash.Value,
            Git => _git.Value,
            Ripgrep => _ripgrep.Value,
            Pwsh => _pwsh.Value,
            _ => throw new ArgumentException($"'{name}' is not a program CodeNinja resolves", nameof(name))
        };
    }

    /// <summary><see cref="Find" />, or the failure a start of a missing program has.</summary>
    /// <exception cref="Win32Exception"><paramref name="name" /> is not found.</exception>
    public static string Require(string name)
    {
        return Find(name) ?? throw new Win32Exception(_FileNotFound, $"{name} was not found in a folder of PATH");
    }

    /// <summary>
    ///     The path of <paramref name="name" /> through <paramref name="lookup" />, the one resolver behind <see cref="Find" />.
    ///     Under the Windows bash policy, the Git for Windows root comes from the path <paramref name="git" /> gives, or
    ///     from git looked up through <paramref name="lookup" /> when it is null.
    /// </summary>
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

    /// <summary>
    ///     The Git for Windows root of <paramref name="git" />: the parent of its <c>cmd</c> or <c>bin</c> folder, or two up
    ///     from a <c>bin</c> under a <c>mingw*</c> or <c>clang*</c> folder; null in any other folder.
    /// </summary>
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

    /// <summary>
    ///     Whether <paramref name="bash" /> is WSL's: under <paramref name="systemRoot" /> (<c>System32\bash.exe</c>) or in a
    ///     folder named <c>WindowsApps</c> (the Store app's alias).
    /// </summary>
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

    /// <summary>What a lookup searches.</summary>
    /// <param name="Path">The <c>PATH</c> value.</param>
    /// <param name="Extensions">The extensions tried after a name without one: <c>PATHEXT</c>'s on Windows, none elsewhere.</param>
    /// <param name="WindowsBash">Whether bash is found by the Windows policy (see <see cref="ExecutablePaths" />).</param>
    /// <param name="SystemRoot">The Windows folder, under which a bash is WSL's; null when none.</param>
    internal sealed record Lookup(string? Path, IReadOnlyList<string> Extensions, bool WindowsBash, string? SystemRoot)
    {
        /// <summary>
        ///     The lookup of a process whose environment variables <paramref name="environment" /> reads: its <c>PATH</c>,
        ///     and on Windows (<paramref name="isWindows" />) its <c>PATHEXT</c> and <c>%SystemRoot%</c>, else the Windows
        ///     folder.
        /// </summary>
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
