using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CodeNinja.Config;

public sealed partial record VerifyRecipeSettings
{
    [JsonIgnore]
    public IReadOnlyList<string> Inputs
    {
        get => JsonInputs ?? [];
        init => JsonInputs = value.Count == 0 ? null : value;
    }

    [JsonIgnore]
    public IReadOnlyList<string> Outputs
    {
        get => JsonOutputs ?? [];
        init => JsonOutputs = value.Count == 0 ? null : value;
    }

    [JsonIgnore]
    public IReadOnlyList<string> Build
    {
        get => JsonBuild ?? [];
        init => JsonBuild = value.Count == 0 ? null : value;
    }

    [JsonIgnore]
    public bool Reuse
    {
        get => JsonReuse ?? !TestOnly;
        init => JsonReuse = value;
    }

    // Keep omissions distinct from empty arrays or explicit reuse choices on the wire.
    [JsonInclude, JsonPropertyName("inputs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal IReadOnlyList<string>? JsonInputs { get; init; }

    [JsonInclude, JsonPropertyName("outputs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal IReadOnlyList<string>? JsonOutputs { get; init; }

    [JsonInclude, JsonPropertyName("build"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal IReadOnlyList<string>? JsonBuild { get; init; }

    [JsonInclude, JsonPropertyName("reuse"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal bool? JsonReuse { get; init; }

    [JsonIgnore]
    internal bool TestOnly => Build.Count == 0;

    [JsonPropertyName("test"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Test { get; init; }

    [JsonPropertyName("exclude"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Exclude { get; init; }

    [JsonPropertyName("filterArgs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? FilterArgs { get; init; }

    [JsonPropertyName("environment"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Environment { get; init; }

    internal const string Development = "development";
    internal const string Isolated = "isolated";
    internal const string ReportArgument = "{report}";
    internal const string FilterArgument = "{filter}";
    internal const int MaxTestFilterLength = 256;

    // Keep this compatible with JSON Schema's regex syntax. The final assertion requires absolute
    // end of input in both regex engines, unlike '$' which can also match before a final newline.
    internal const string TestFilterPattern = @"^(?! *-)(?!.*(?:^|[ (:\[])/)(?!.*(?:^|[ (/\[])[A-Za-z]:(?!:))(?!.*(?:^|[ /(:\[])\.\.(?=$|[ /):\]]))(?=.*[A-Za-z0-9_])\^?[A-Za-z0-9_.:/()\[\] -]+\$?(?![\s\S])";

    private const int _MaxItems = 64;
    private const int _MaxArgvLength = 8192;
    private static readonly SensitiveFiles _defaultSensitive = new(AppContext.BaseDirectory);

    internal void Validate(string file, SensitiveFiles? sensitive = null)
    {
        sensitive ??= _defaultSensitive;
        var roots = new PathNode("");
        if (JsonInputs is not null) ValidatePaths(JsonInputs, "inputs", file, roots, sensitive);
        if (Exclude is not null) ValidatePaths(Exclude, "exclude", file, new PathNode(""), sensitive);
        if (JsonBuild is not null) ValidateCommand(JsonBuild, "build", file, sensitive);
        if (JsonOutputs is not null)
        {
            if (TestOnly) throw Invalid(file, "outputs", "Verify outputs require a build command");
            ValidatePaths(JsonOutputs, "outputs", file, roots, sensitive);
        }
        if (Test is not null) ValidateCommand(Test, "test", file, sensitive);
        else if (TestOnly) throw Invalid(file, "test", "A Verify recipe needs a build or test command");

        if (TestOnly && Reuse) throw Invalid(file, "reuse", "Test-only Verify recipes cannot enable reuse");
        if (FilterArgs is not null) ValidateFilterArgs(FilterArgs, file);
        if (Environment is not (null or Development or Isolated))
            throw Invalid(file, "environment", "Expected 'development' or 'isolated'");
    }

    private static void ValidatePaths(
        IReadOnlyList<string> paths,
        string name,
        string file,
        PathNode roots,
        SensitiveFiles sensitive)
    {
        if (paths.Count is < 1 or > _MaxItems)
            throw Invalid(file, name, $"Expected 1–{_MaxItems} checkout-relative paths or globs");

        foreach (var path in paths)
        {
            if (!IsPortablePattern(path))
                throw Invalid(file, name, "Expected a portable relative path or glob with forward slashes; '**' must occupy an entire segment");

            try
            {
                if (IsExcludedState(path) || IsRestrictedPath(path, sensitive))
                    throw Invalid(file, name, "Verify paths cannot name sensitive files or runner state");

                if (!TryAddPath(roots, path, disjointLiteral: name != "exclude" && !IsPattern(path)))
                    throw Invalid(file, name, "Verify paths cannot duplicate or alias another declared path; literal inputs and outputs cannot overlap");
            }
            catch (Exception ex) when (ex is IOException or ArgumentException)
            {
                throw Invalid(file, name, "Cannot validate a portable spelling for a Verify path");
            }
        }
    }

    internal static bool IsPattern(string path) => path.AsSpan().ContainsAny("*?");

    internal static bool IsPortablePath([NotNullWhen(true)] string? path) => IsPortablePathForm(path, allowPattern: false);

    // '*' and '?' match within a segment; standalone '**' spans zero or more segments.
    internal static bool IsPortablePattern([NotNullWhen(true)] string? path) => IsPortablePathForm(path, allowPattern: true);

    private static bool IsPortablePathForm([NotNullWhen(true)] string? path, bool allowPattern) =>
        path is { Length: > 0 and <= 4096 } && path.AsSpan().Count('/') < 128 &&
        !path.AsSpan().ContainsAny("\\:\"<>|[]{}\ufffd") && (allowPattern || !IsPattern(path)) && !path.Any(IsUnsafeText) &&
        path.Split('/').All(part => part.Length != 0 && Encoding.UTF8.GetByteCount(part) <= 255 &&
            part == part.Trim() && !part.EndsWith('.') && !IsReservedWindowsName(part) &&
            (part == "**" || !part.Contains("**", StringComparison.Ordinal)));

    private static bool IsReservedWindowsName(string name)
    {
        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        if (stem.Length == 4 && stem[..3] is "COM" or "LPT" && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³') return true;
        var tilde = stem.LastIndexOf('~');
        return tilde >= 0 && tilde < stem.Length - 1 && stem[(tilde + 1)..].All(char.IsAsciiDigit);
    }

    internal static bool IsExcludedState(string path) => path.Split('/').Any(part => CheckpointNames.Alias(part).ToLowerInvariant() is
        ".git" or "git~1" or ".hg" or ".svn" or ".bzr" or ".agents" or ".codeninja" or ".claude" or ".codex" or ".gemini" or
        ".cursor" or ".windsurf" or ".idea" or ".vs" or ".dotnet" or ".ds_store" or ".ssh" or ".aws" or ".gnupg" or ".azure" or ".kube");

    // Test all ancestors too (for example, '.env.local/config' and custom sensitive directory names).
    internal static bool IsRestrictedPath(string path, SensitiveFiles sensitive)
    {
        while (true)
        {
            var name = Path.GetFileName(path).ToLowerInvariant();
            if (name is ".git" or ".agents" or ".codeninja" or ".claude" or ".codex" or ".gemini" or
                ".ssh" or ".aws" or ".gnupg" or ".azure" or ".kube" or "credentials" or "secrets" ||
                name.StartsWith(".env", StringComparison.Ordinal) ||
                Path.GetExtension(name) is ".snk" or ".jks" or ".keystore" ||
                sensitive.IsSensitiveForCheckpoint(path)) return true;

            var slash = path.LastIndexOf('/');
            if (slash < 0) return false;
            path = path[..slash];
        }
    }

    private static bool TryAddPath(PathNode node, string path, bool disjointLiteral)
    {
        foreach (var part in path.Split('/'))
        {
            if (disjointLiteral && node.DeclaredLiteral) return false;
            node.HasLiteralDescendant |= disjointLiteral;
            var alias = CheckpointNames.Alias(part);
            if (!node.Children.TryGetValue(alias, out var next))
                node.Children.Add(alias, next = new PathNode(part));
            else if (next.Spelling != part) return false;
            node = next;
        }

        if (node.Declared || disjointLiteral && node.HasLiteralDescendant) return false;
        node.DeclaredLiteral = disjointLiteral;
        return node.Declared = true;
    }

    private sealed class PathNode(string spelling)
    {
        internal string Spelling { get; } = spelling;
        internal bool Declared { get; set; }
        internal bool DeclaredLiteral { get; set; }
        internal bool HasLiteralDescendant { get; set; }
        internal Dictionary<string, PathNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static void ValidateCommand(IReadOnlyList<string> argv, string field, string file, SensitiveFiles sensitive)
    {
        if (argv.Count is < 1 or > _MaxItems || !IsExecutableName(argv[0], sensitive))
            throw Invalid(file, field, $"Expected an argv array of 1–{_MaxItems} strings starting with an executable name or checkout-relative executable path, not a shell or launcher");

        if (!AreLiteralArguments(argv, start: 1, field == "test" ? ReportArgument : null, placeholderRequired: false))
            throw Invalid(file, field, "Expected bounded literal arguments without absolute paths or parent traversal; only test may use one exact {report} argument");
    }

    private void ValidateFilterArgs(IReadOnlyList<string> argv, string file)
    {
        if (Test is null) throw Invalid(file, "filterArgs", "Verify filterArgs require a test command");
        if (argv.Count is < 1 or > _MaxItems || !AreLiteralArguments(argv, start: 0, FilterArgument, placeholderRequired: true))
            throw Invalid(file, "filterArgs", $"Expected 1–{_MaxItems} bounded literal arguments containing exactly one exact {{filter}} argument");
    }

    private static bool AreLiteralArguments(IReadOnlyList<string> argv, int start, string? placeholder, bool placeholderRequired)
    {
        var seen = false;
        var length = start == 1 ? argv[0].Length : 0;
        for (var i = start; i < argv.Count; i++)
        {
            var arg = argv[i];
            if (placeholder is not null && !seen && arg == placeholder) seen = true;
            else if (!IsLiteralArgument(arg)) return false;
            length += arg.Length;
        }
        return length <= _MaxArgvLength && (!placeholderRequired || seen);
    }

    private static bool IsLiteralArgument(string? arg)
    {
        if (arg is not { Length: > 0 and <= 1024 } || string.IsNullOrWhiteSpace(arg) ||
            arg.Any(IsUnsafeText) || arg.AsSpan().ContainsAny("{};|&<>`$")) return false;

        var value = arg.AsSpan();
        // Common compiler options accept a path immediately after the short option name.
        if (value is ['-', 'I' or 'L' or 'o' or 'B' or 'F', ..] && !IsRelativeArgument(value[2..])) return false;
        var equals = value.IndexOf('=');
        return IsRelativeArgument(value) && (equals < 0 || IsRelativeArgument(value[(equals + 1)..]));
    }

    private static bool IsRelativeArgument(ReadOnlySpan<char> value)
    {
        value = value.Trim().Trim('"').Trim('\'');
        if (value.IsEmpty) return true;
        if (value[0] is '/' or '\\' || value is [var drive, ':', ..] && char.IsAsciiLetter(drive)) return false;
        foreach (var range in value.SplitAny("/\\"))
        {
            if (value[range].SequenceEqual("..")) return false;
        }
        return true;
    }

    internal static bool IsExecutableName([NotNullWhen(true)] string? name) => IsExecutableName(name, _defaultSensitive);

    private static bool IsExecutableName([NotNullWhen(true)] string? name, SensitiveFiles sensitive)
    {
        if (name is null) return false;
        var path = name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name;
        if (!IsPortablePath(path) || path.AsSpan().ContainsAny(";|&<>`$") || !IsExecutableLeaf(path[(path.LastIndexOf('/') + 1)..]))
            return false;

        try { return !IsExcludedState(path) && !IsRestrictedPath(path, sensitive); }
        catch (Exception ex) when (ex is IOException or ArgumentException) { return false; }
    }

    private static bool IsExecutableLeaf(string name)
    {
        if (name.Length is < 1 or > 128 || !char.IsAsciiLetterOrDigit(name[0]) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))) return false;

        var lower = name.ToLowerInvariant();
        var extension = Path.GetExtension(lower);
        if (extension is ".cmd" or ".bat" or ".ps1") return false;
        var stem = extension is ".exe" or ".com" ? lower[..^4] : lower;
        return stem is not ("sh" or "ash" or "bash" or "csh" or "dash" or "fish" or "ksh" or "tcsh" or "zsh" or
            "cmd" or "command" or "powershell" or "pwsh" or "env" or "busybox" or "sudo" or "doas" or "xargs" or "wsl");
    }

    internal static bool IsTestFilter([NotNullWhen(true)] string? filter) =>
        filter is { Length: > 0 and <= MaxTestFilterLength } && TestFilterRegex().IsMatch(filter);

    [GeneratedRegex(TestFilterPattern, RegexOptions.CultureInvariant)]
    private static partial Regex TestFilterRegex();

    private static SettingsValidationException Invalid(string file, string property, string reason) => new(file, $"{VerifyToolSettings.RecipeKey}.{property}", reason);

    private static bool IsUnsafeText(char c) => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format;
}
