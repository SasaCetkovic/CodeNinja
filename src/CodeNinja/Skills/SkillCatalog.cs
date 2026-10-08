using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CodeNinja.Skills;

/// <summary>A discovered skill's metadata. Its file path is retained for later activation only.</summary>
public sealed record SkillMetadata(string Name, string Description, string FilePath);

/// <summary>An immutable, metadata-only snapshot of the available skills.</summary>
public sealed class SkillCatalog
{
    private static readonly Regex NamePattern = new("\\A[a-z0-9]+(?:-[a-z0-9]+)*\\z", RegexOptions.CultureInvariant);

    private static readonly UTF8Encoding Utf8 = new(false, true);

    // Output is model-facing text, not HTML: keep non-ASCII and markup characters readable.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private SkillCatalog(IEnumerable<SkillMetadata> entries)
    {
        Entries = Array.AsReadOnly(entries.OrderBy(s => s.Name, StringComparer.Ordinal).ToArray());

        // JSON quoting preserves multiline descriptions and prevents metadata from introducing sections.
        Text = Entries.Count == 0
            ? string.Empty
            : "Available skills\n" + string.Join("\n",
                Entries.Select(s => $"- {s.Name}: {JsonSerializer.Serialize(s.Description, Json)}"));
    }

    public static SkillCatalog Empty { get; } = new([]);

    public IReadOnlyList<SkillMetadata> Entries { get; }
    public string Text { get; }

    /// <summary>Restrict metadata and activation paths together; null keeps all, empty keeps none.</summary>
    public SkillCatalog Filter(IEnumerable<string>? names)
    {
        if (names is null) return this;
        var allowed = new HashSet<string>(names, StringComparer.Ordinal);
        var entries = Entries.Where(e => allowed.Contains(e.Name)).ToArray();

        return entries.Length == 0 ? Empty : new SkillCatalog(entries);
    }

    public static SkillCatalog Discover(string projectRoot, Settings? settings = null,
        string? userHomeOverride = null, string? xdgConfigHomeOverride = null, Action<string>? warning = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        var home = userHomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configDirectory = Path.GetDirectoryName(SettingsLoader.ResolveUserConfigPath(xdgConfigHomeOverride, userHomeOverride))!;
        var claudeEnabled = settings?.Claude?.Skills ?? true;
        var roots = new List<string> { Path.Combine(projectRoot, ".agents", "skills") };
        if (claudeEnabled) roots.Add(Path.Combine(projectRoot, ".claude", "skills"));
        roots.Add(Path.Combine(configDirectory, "skills"));
        if (claudeEnabled) roots.Add(Path.Combine(home, ".claude", "skills"));

        var entries = new Dictionary<string, SkillMetadata>(StringComparer.Ordinal);
        foreach (var root in roots) Visit(root, entries, warning);

        return entries.Count == 0 ? Empty : new SkillCatalog(entries.Values);
    }

    private static void Visit(string directory, Dictionary<string, SkillMetadata> entries, Action<string>? warning)
    {
        string[] children;
        try
        {
            // Do not follow directory symlinks, including a symlink used as a discovery root.
            var attributes = File.GetAttributes(directory);

            if ((attributes & FileAttributes.ReparsePoint) != 0) return;

            if ((attributes & FileAttributes.Directory) == 0) throw new IOException("skill root is not a directory");
            children = Directory.GetFileSystemEntries(directory).Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn(warning, directory, ex.Message);

            return;
        }

        foreach (var child in children)
            try
            {
                var attributes = File.GetAttributes(child);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if ((attributes & FileAttributes.ReparsePoint) == 0) Visit(child, entries, warning);
                }
                else if (Path.GetFileName(child) == "SKILL.md")
                {
                    var skill = ReadMetadata(child);
                    entries.TryAdd(skill.Name, skill);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or YamlException or FormatException or DecoderFallbackException)
            {
                Warn(warning, child, ex.Message);
            }
    }

    private static SkillMetadata ReadMetadata(string path)
    {
        if (new FileInfo(path).Length == 0) throw new FormatException("empty skill metadata file");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);

        if (ReadLine(file)?.TrimStart('\uFEFF') != "---") throw new FormatException("missing YAML frontmatter");
        var header = new StringBuilder();
        string? line;
        while ((line = ReadLine(file)) != null && line != "---") header.Append(line).Append('\n');

        if (line == null) throw new FormatException("missing frontmatter closing delimiter");

        var yaml = new YamlStream();
        yaml.Load(new StringReader(header.ToString()));

        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode mapping)
            throw new FormatException("frontmatter must be a YAML mapping");

        string RequiredScalar(string key)
        {
            if (!mapping.Children.TryGetValue(new YamlScalarNode(key), out var node) ||
                node is not YamlScalarNode scalar || scalar.Value == null ||
                scalar.Tag == "tag:yaml.org,2002:null" ||
                (scalar.Tag != "tag:yaml.org,2002:str" && scalar.Style == ScalarStyle.Plain &&
                 scalar.Value is "" or "~" or "null" or "Null" or "NULL"))
                throw new FormatException($"'{key}' must be a nonblank scalar");

            return scalar.Value;
        }

        var name = RequiredScalar("name");
        var description = RequiredScalar("description");

        if (name.Length is < 1 or > 64 || !NamePattern.IsMatch(name))
            throw new FormatException("invalid skill name");

        if (name != Path.GetFileName(Path.GetDirectoryName(path)))
            throw new FormatException("skill name must match its folder name");

        if (string.IsNullOrWhiteSpace(description) || description.Length > 1024)
            throw new FormatException("description must be nonblank and at most 1024 characters");

        return new SkillMetadata(name, description, Path.GetFullPath(path));
    }

    // Read exactly through the closing delimiter, without buffering or decoding any skill body.
    private static string? ReadLine(FileStream stream)
    {
        var bytes = new List<byte>();
        int value;
        while ((value = stream.ReadByte()) >= 0 && value != '\n') bytes.Add((byte)value);

        if (value < 0 && bytes.Count == 0) return null;
        if (bytes.Count > 0 && bytes[^1] == '\r') bytes.RemoveAt(bytes.Count - 1);

        return Utf8.GetString(bytes.ToArray());
    }

    private static void Warn(Action<string>? warning, string path, string reason)
    {
        warning?.Invoke($"warning: cannot discover skill at {path}: {reason.ReplaceLineEndings(" ")}");
    }
}