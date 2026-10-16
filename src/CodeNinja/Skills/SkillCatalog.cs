using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CodeNinja.Skills;

/// <summary>A discovered skill's metadata. Its file path is retained for later activation only.</summary>
public sealed record SkillMetadata(string Name, string Description, string FilePath);

/// <summary>An immutable, metadata-only snapshot of the available skills.</summary>
public sealed partial class SkillCatalog
{
    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private SkillCatalog(IEnumerable<SkillMetadata> entries)
    {
        Entries = Array.AsReadOnly(entries.OrderBy(s => s.Name, StringComparer.Ordinal).ToArray());

        // JSON quoting preserves multiline descriptions and prevents metadata from introducing sections.
        Text = Entries.Count == 0
            ? string.Empty
            : "Available skills\n" + string.Join("\n", Entries.Select(s => $"- {s.Name}: {JsonSerializer.Serialize(s.Description, JsonText.Relaxed)}"));
    }

    public static SkillCatalog Empty { get; } = new([]);

    public IReadOnlyList<SkillMetadata> Entries { get; }
    public string Text { get; }

    /// <summary>Restrict metadata and activation paths together; null keeps all, empty keeps none.</summary>
    public SkillCatalog Filter(IEnumerable<string>? names)
    {
        if (names is null)
        {
            return this;
        }

        var allowed = new HashSet<string>(names, StringComparer.Ordinal);
        var entries = Entries.Where(e => allowed.Contains(e.Name)).ToArray();

        return entries.Length == 0 ? Empty : new SkillCatalog(entries);
    }

    public static SkillCatalog Discover(
        string projectRoot,
        Settings? settings = null,
        string? userHomeOverride = null,
        string? xdgConfigHomeOverride = null,
        Action<string>? warning = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        var home = userHomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configDirectory = Path.GetDirectoryName(SettingsLoader.ResolveUserConfigPath(xdgConfigHomeOverride, userHomeOverride))!;
        var claudeEnabled = settings?.Claude?.Skills ?? true;
        var roots = new List<string> { Path.Combine(projectRoot, ".agents", "skills") };
        if (claudeEnabled)
        {
            roots.Add(Path.Combine(projectRoot, ".claude", "skills"));
        }

        roots.Add(Path.Combine(configDirectory, "skills"));
        if (claudeEnabled)
        {
            roots.Add(Path.Combine(home, ".claude", "skills"));
        }

        var entries = new Dictionary<string, SkillMetadata>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            DefinitionFiles.Walk(
                root,
                "skill root is not a directory",
                path => Path.GetFileName(path) == "SKILL.md",
                path =>
                {
                    var skill = ReadMetadata(path);
                    entries.TryAdd(skill.Name, skill);
                },
                (path, reason) => Warn(warning, path, reason));
        }

        return entries.Count == 0 ? Empty : new SkillCatalog(entries.Values);
    }

    private static SkillMetadata ReadMetadata(string path)
    {
        if (new FileInfo(path).Length == 0)
        {
            throw new FormatException("empty skill metadata file");
        }

        // Reads exactly through the closing delimiter, without decoding any skill body.
        var split = Frontmatter.ReadHeader(path, _utf8);
        var mapping = Frontmatter.Mapping(HeaderOf(split));
        var name = RequiredScalar(mapping, "name");
        var description = RequiredScalar(mapping, "description");

        if (name.Length is < 1 or > 64 || !NamePattern().IsMatch(name))
        {
            throw new FormatException("invalid skill name");
        }

        if (name != Path.GetFileName(Path.GetDirectoryName(path)))
        {
            throw new FormatException("skill name must match its folder name");
        }

        if (string.IsNullOrWhiteSpace(description) || description.Length > 1024)
        {
            throw new FormatException("description must be nonblank and at most 1024 characters");
        }

        return new SkillMetadata(name, description, Path.GetFullPath(path));
    }

    private static string RequiredScalar(YamlMappingNode mapping, string key)
    {
        if (!mapping.Children.TryGetValue(new YamlScalarNode(key), out var node) ||
            node is not YamlScalarNode scalar || scalar.Value == null ||
            scalar.Tag == "tag:yaml.org,2002:null" ||
            (scalar.Tag != "tag:yaml.org,2002:str" && scalar.Style == ScalarStyle.Plain &&
             scalar.Value is "" or "~" or "null" or "Null" or "NULL"))
        {
            throw new FormatException($"'{key}' must be a nonblank scalar");
        }

        return scalar.Value;
    }

    [GeneratedRegex("\\A[a-z0-9]+(?:-[a-z0-9]+)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    /// <summary>The header of a skill file's frontmatter, or the format error a missing or unclosed one is.</summary>
    internal static string HeaderOf(FrontmatterSplit split)
    {
        return split.Status switch
        {
            FrontmatterStatus.Found => split.Header,
            FrontmatterStatus.Missing => throw new FormatException("missing YAML frontmatter"),
            _ => throw new FormatException("missing frontmatter closing delimiter")
        };
    }

    private static void Warn(Action<string>? warning, string path, string reason)
    {
        warning?.Invoke($"warning: cannot discover skill at {path}: {reason.ReplaceLineEndings(" ")}");
    }
}