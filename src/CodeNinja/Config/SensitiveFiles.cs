using System.Globalization;
using System.IO.Enumeration;
using System.Security;

namespace CodeNinja.Config;

/// <summary>
///     The sensitive-file denylist: the one matcher <c>Grep</c>, <c>Glob</c>, <c>Search</c> and the
///     <c>hook.askBrake</c> state filter share. It holds the fixed <see cref="_defaultPatterns" /> plus the patterns
///     <c>search.sensitiveFiles</c> adds; patterns only accumulate, so nothing can remove a default.
/// </summary>
/// <remarks>
///     <c>*</c> matches any run of characters (path separators included) and <c>?</c> one character; <c>\</c> makes the next
///     character literal, and every other character (<c>[</c> and <c>{</c> included) is literal. A pattern without <c>/</c> matches the file name. A pattern with <c>/</c> matches the path relative to the
///     project root, with <c>/</c> separators and an optional leading <c>/</c>; a file outside the root is checked only
///     against the patterns without <c>/</c>. Matching is case-sensitive, except on Windows. This is hygiene for search
///     results and Jev requests, not a security boundary: <c>Read</c> and the shell tool (<c>Bash</c> or <c>PowerShell</c>)
///     are never filtered.
/// </remarks>
public sealed class SensitiveFiles
{
    private const string _EnvPattern = ".env*";

    /// <summary>The built-in patterns, always applied.</summary>
    private static readonly IReadOnlyList<string> _defaultPatterns = [".env*", "*.pem", "*.key", "*.pfx", "id_*", ".npmrc", "secrets.*", "auth.json"];

    /// <summary>Env templates exempt from the default <c>.env*</c> only; a pattern a user or project adds still applies.</summary>
    private static readonly IReadOnlyList<string> _templateExceptions = [".env.example", ".env.sample", ".env.template"];

    private readonly string[] _extraNamePatterns;
    private readonly string[] _extraPathPatterns;

    private readonly string _root;

    /// <param name="projectRoot">The root that relative paths resolve against and slash patterns are relative to.</param>
    /// <param name="extraPatterns">Patterns added by settings; blank entries are skipped and duplicates dropped.</param>
    public SensitiveFiles(string projectRoot, IEnumerable<string>? extraPatterns = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        var extras = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pattern in extraPatterns ?? [])
        {
            if (!string.IsNullOrWhiteSpace(pattern) && seen.Add(pattern))
            {
                extras.Add(pattern);
            }
        }

        _extraNamePatterns = extras.Where(p => !p.Contains('/')).ToArray();

        // A leading '/' only anchors the pattern at the root, which every relative path already is.
        _extraPathPatterns = extras.Where(p => p.Contains('/')).Select(p => p.StartsWith('/') ? p[1..] : p).ToArray();
    }

    /// <summary>Builds the configured matcher: the project root plus the merged <c>search.sensitiveFiles</c>.</summary>
    public static SensitiveFiles FromSettings(string projectRoot, Settings? settings)
    {
        return new SensitiveFiles(projectRoot, settings?.Search?.SensitiveFiles);
    }

    /// <summary>
    ///     Whether <paramref name="path" /> (absolute, or relative to the project root) names a sensitive file. Never
    ///     throws: a path that cannot be resolved returns false.
    /// </summary>
    public bool IsSensitive(string path)
    {
        if (string.IsNullOrEmpty(path) || FullPathOrNull(path) is not { } full)
        {
            return false;
        }

        var name = Path.GetFileName(full);

        if (name.Length == 0)
        {
            return false;
        }

        return MatchesDefault(name) || MatchesExtraName(name) || MatchesExtraPath(full);
    }

    /// <summary>The first line of a tool result that withheld <paramref name="count" /> matches.</summary>
    public static string WithheldNotice(int count)
    {
        return count == 1
            ? "[1 match in sensitive files withheld]"
            : $"[{count.ToString(CultureInfo.InvariantCulture)} matches in sensitive files withheld]";
    }

    /// <summary><paramref name="path" /> resolved against the project root; null when it cannot be resolved.</summary>
    private string? FullPathOrNull(string path)
    {
        try
        {
            return Path.GetFullPath(path, _root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException
                                       or SecurityException)
        {
            return null;
        }
    }

    /// <summary>Whether a default pattern matches the file name; the env templates are exempt from <c>.env*</c> only.</summary>
    private static bool MatchesDefault(string name)
    {
        foreach (var pattern in _defaultPatterns)
        {
            if (Matches(pattern, name) && !(pattern == _EnvPattern && IsTemplate(name)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether an added pattern without <c>/</c> matches the file name.</summary>
    private bool MatchesExtraName(string name)
    {
        foreach (var pattern in _extraNamePatterns)
        {
            if (Matches(pattern, name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether an added pattern with <c>/</c> matches the path relative to the project root.</summary>
    private bool MatchesExtraPath(string full)
    {
        if (_extraPathPatterns.Length == 0 || RelativeToRoot(full) is not { } relative)
        {
            return false;
        }

        foreach (var pattern in _extraPathPatterns)
        {
            if (Matches(pattern, relative))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTemplate(string name)
    {
        return _templateExceptions.Any(template => string.Equals(template, name, ProjectPaths.Comparison));
    }

    private static bool Matches(string pattern, string text)
    {
        return FileSystemName.MatchesSimpleExpression(pattern, text, ProjectPaths.IgnoreCase);
    }

    /// <summary>The path below the root with <c>/</c> separators, or null for the root itself and paths outside it.</summary>
    private string? RelativeToRoot(string full)
    {
        var prefix = Path.EndsInDirectorySeparator(_root) ? _root : _root + Path.DirectorySeparatorChar;

        if (full.Length <= prefix.Length || !full.StartsWith(prefix, ProjectPaths.Comparison))
        {
            return null;
        }

        var relative = full[prefix.Length..];
        if (Path.DirectorySeparatorChar != '/')
        {
            relative = relative.Replace(Path.DirectorySeparatorChar, '/');
        }

        if (Path.AltDirectorySeparatorChar != '/' && Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar)
        {
            relative = relative.Replace(Path.AltDirectorySeparatorChar, '/');
        }

        return relative;
    }
}
