using System.Globalization;
using System.IO.Enumeration;
using System.Security;

namespace CodeNinja.Config;

/// <summary>
///     The sensitive-file denylist (FR20, Story 9.2): the one matcher <c>Grep</c>, <c>Glob</c>, <c>Search</c> and the
///     <c>hook.askBrake</c> state filter share. It holds the fixed <see cref="DefaultPatterns" /> plus the patterns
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
    private const string EnvPattern = ".env*";

    /// <summary>The built-in patterns, always applied.</summary>
    public static readonly IReadOnlyList<string> DefaultPatterns =
        [".env*", "*.pem", "*.key", "*.pfx", "id_*", ".npmrc", "secrets.*", "auth.json"];

    /// <summary>Env templates exempt from the default <c>.env*</c> only; a pattern a user or project adds still applies.</summary>
    public static readonly IReadOnlyList<string> TemplateExceptions = [".env.example", ".env.sample", ".env.template"];

    private static readonly bool IgnoreCase = OperatingSystem.IsWindows();

    private static readonly StringComparison PathComparison = IgnoreCase
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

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
            if (!string.IsNullOrWhiteSpace(pattern) && seen.Add(pattern))
                extras.Add(pattern);

        ExtraPatterns = extras;
        _extraNamePatterns = extras.Where(p => !p.Contains('/')).ToArray();

        // A leading '/' only anchors the pattern at the root, which every relative path already is.
        _extraPathPatterns = extras.Where(p => p.Contains('/')).Select(p => p.StartsWith('/') ? p[1..] : p).ToArray();
    }

    /// <summary>The patterns settings added (deduplicated, in order), excluding the defaults.</summary>
    public IReadOnlyList<string> ExtraPatterns { get; }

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
        if (string.IsNullOrEmpty(path)) return false;
        string full;
        try
        {
            full = Path.GetFullPath(path, _root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException
                                       or SecurityException)
        {
            return false;
        }

        var name = Path.GetFileName(full);

        if (name.Length == 0) return false;

        foreach (var pattern in DefaultPatterns)
            if (Matches(pattern, name) && !(pattern == EnvPattern && IsTemplate(name)))
                return true;

        foreach (var pattern in _extraNamePatterns)
            if (Matches(pattern, name))
                return true;

        if (_extraPathPatterns.Length == 0 || RelativeToRoot(full) is not { } relative) return false;

        foreach (var pattern in _extraPathPatterns)
            if (Matches(pattern, relative))
                return true;

        return false;
    }

    /// <summary>The first line of a tool result that withheld <paramref name="count" /> matches.</summary>
    public static string WithheldNotice(int count)
    {
        return count == 1
            ? "[1 match in sensitive files withheld]"
            : $"[{count.ToString(CultureInfo.InvariantCulture)} matches in sensitive files withheld]";
    }

    private static bool IsTemplate(string name)
    {
        return TemplateExceptions.Any(template => string.Equals(template, name, PathComparison));
    }

    private static bool Matches(string pattern, string text)
    {
        return FileSystemName.MatchesSimpleExpression(pattern, text, IgnoreCase);
    }

    /// <summary>The path below the root with <c>/</c> separators, or null for the root itself and paths outside it.</summary>
    private string? RelativeToRoot(string full)
    {
        var prefix = Path.EndsInDirectorySeparator(_root) ? _root : _root + Path.DirectorySeparatorChar;

        if (full.Length <= prefix.Length || !full.StartsWith(prefix, PathComparison)) return null;
        var relative = full[prefix.Length..];
        if (Path.DirectorySeparatorChar != '/') relative = relative.Replace(Path.DirectorySeparatorChar, '/');
        if (Path.AltDirectorySeparatorChar != '/' && Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar)
            relative = relative.Replace(Path.AltDirectorySeparatorChar, '/');

        return relative;
    }
}