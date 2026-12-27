using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace CodeNinja.Config;

// A conservative alias check for checkpoints, never a file identity. APFS can fold a single
// character to several (e.g. Straße/STRASSE), which OrdinalIgnoreCase and glob matching cannot.
internal static partial class CheckpointNames
{
    internal static string Alias(string value)
    {
        if (Ascii.IsValid(value)) return value;
        if (!OperatingSystem.IsMacOS()) return value.Normalize();

        // Canonical caseless matching: decompose before folding, then return to NFC. ICU's
        // full case fold expands a code point to at most three. Never use a partial result.
        var source = value.Normalize(NormalizationForm.FormD);
        Span<char> buffer = source.Length <= 256 ? stackalloc char[source.Length * 3] : new char[checked(source.Length * 3)];
        var error = 0;
        try
        {
            var length = Fold(buffer, buffer.Length, source, source.Length, 0, ref error);
            if (error > 0 || length <= 0 || length > buffer.Length) throw new IOException("Cannot fold checkpoint name.");
            return new string(buffer[..length]).Normalize();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new IOException("Cannot match checkpoint names without macOS Unicode support.", ex);
        }
    }

    [LibraryImport("/usr/lib/libicucore.dylib", EntryPoint = "u_strFoldCase", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int Fold(Span<char> destination, int capacity, string source, int length, uint options, ref int error);
}

// This filter limits accidental disclosure in search results and Jev requests.
// It cannot enforce access control: Read and shell tools bypass it.
public sealed class SensitiveFiles
{
    private const string _EnvPattern = ".env*";

    private static readonly IReadOnlyList<string> _defaultPatterns = [".env*", "*.pem", "*.key", "*.pfx", "id_*", ".npmrc", "secrets.*", "auth.json"];

    // A template exception must never override an explicit user or project pattern.
    private static readonly IReadOnlyList<string> _templateExceptions = [".env.example", ".env.sample", ".env.template"];

    private readonly string[] _extraNamePatterns;
    private readonly string[] _extraPathPatterns;

    private readonly string _root;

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

    public static SensitiveFiles FromSettings(string projectRoot, Settings? settings)
    {
        return new SensitiveFiles(projectRoot, settings?.Search?.SensitiveFiles);
    }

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

        return MatchesDefault(name) || MatchesExtra(_extraNamePatterns, name) ||
            _extraPathPatterns.Length != 0 && RelativeToRoot(full) is { } relative && MatchesExtra(_extraPathPatterns, relative);
    }

    // Checkpoints supply validated, slash-separated relative paths. For exclusions (never for
    // identity), err on the side of withholding case and Unicode aliases even on mixed volumes.
    internal bool IsSensitiveForCheckpoint(string relative)
    {
        var name = Path.GetFileName(relative);
        return MatchesDefault(name) || MatchesExtra(_extraNamePatterns, name, includeAliases: true) ||
            MatchesExtra(_extraPathPatterns, relative, includeAliases: true);
    }

    public static string WithheldNotice(int count)
    {
        return count == 1
            ? "[1 match in sensitive files withheld]"
            : $"[{count.ToString(CultureInfo.InvariantCulture)} matches in sensitive files withheld]";
    }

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

    private static bool MatchesExtra(string[] patterns, string text, bool includeAliases = false)
    {
        string? normalized = null, alias = null;
        foreach (var pattern in patterns)
        {
            // Check the original spelling too: normalization can change how many '?' wildcards match.
            if (FileSystemName.MatchesSimpleExpression(pattern, text, includeAliases || ProjectPaths.IgnoreCase)) return true;
            if (!includeAliases) continue;
            normalized ??= text.Normalize();
            var canonical = pattern.Normalize();
            if ((normalized != text || canonical != pattern) && MatchesAlias(pattern, text, canonical, normalized)) return true;
            if (!OperatingSystem.IsMacOS() || Ascii.IsValid(pattern) && Ascii.IsValid(text)) continue;
            alias ??= CheckpointNames.Alias(text);
            if (MatchesAlias(pattern, text, CheckpointNames.Alias(pattern), alias)) return true;
        }

        return false;
    }

    private static bool MatchesAlias(string pattern, string text, string aliasPattern, string aliasText)
    {
        if (FileSystemName.MatchesSimpleExpression(aliasPattern, aliasText, ignoreCase: true)) return true;
        // A directory may need folding while '?' needs the original leaf width (Straße/ß.txt).
        // Try one mixed spelling, keeping the same whole-path glob and its slash semantics.
        var slash = pattern.LastIndexOf('/');
        if (slash < 0 || !pattern.AsSpan(slash + 1).Contains('?')) return false;
        static string WithRawLeaf(string alias, string raw) =>
            string.Concat(alias.AsSpan(0, alias.LastIndexOf('/') + 1), raw.AsSpan(raw.LastIndexOf('/') + 1));
        return FileSystemName.MatchesSimpleExpression(WithRawLeaf(aliasPattern, pattern), WithRawLeaf(aliasText, text), ignoreCase: true);
    }

    private static bool IsTemplate(string name)
    {
        return _templateExceptions.Any(template => string.Equals(template, name, ProjectPaths.Comparison));
    }

    private static bool Matches(string pattern, string text)
    {
        return FileSystemName.MatchesSimpleExpression(pattern, text, ProjectPaths.IgnoreCase);
    }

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
