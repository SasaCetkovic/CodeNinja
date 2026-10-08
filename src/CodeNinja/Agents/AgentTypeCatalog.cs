using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CodeNinja.Agents;

/// <summary>A frozen reusable agent definition. Null lists are unrestricted; empty lists allow nothing.</summary>
/// <param name="Runner">
///     An external CLI (<see cref="ExternalRunner.Claude" /> or <see cref="ExternalRunner.Agy" />) that
///     runs this type instead of a child session; its <see cref="Model" /> and <see cref="Effort" /> are passed to the CLI
///     verbatim, and <see cref="Tools" /> and <see cref="Skills" /> are ignored.
/// </param>
public sealed record AgentTypeDefinition(
    string Name,
    string Description,
    string Body,
    string? FilePath = null,
    IReadOnlyList<string>? Tools = null,
    string? Model = null,
    string? Mode = null,
    string? PermissionMode = null,
    IReadOnlyList<string>? WriteScope = null,
    string? Context = null,
    IReadOnlyList<string>? Skills = null,
    string? Effort = null,
    string? Runner = null);

/// <summary>Immutable startup/resume snapshot, independent of tool and skill runtime namespaces.</summary>
public sealed class AgentTypeCatalog
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // Output is model-facing text, not HTML: keep non-ASCII and markup characters readable.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Regex Frontmatter = new("\\A\\uFEFF?---\\r?\\n(?<header>[\\s\\S]*?)^---(?:\\r?\\n|\\z)", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly AgentTypeDefinition Reviewer = new("reviewer",
        "Independently review a change for correctness, risks and missing verification.",
        "You are an independent reviewer. Inspect the delegated change and report actionable findings with evidence. Respect the supplied mode and write scope; you cannot delegate further.",
        Mode: "ask", Context: "fresh");

    private static readonly AgentTypeDefinition[] RunnerTypes =
    [
        new(ExternalRunner.Claude,
            "Delegate the task to Claude Code (claude -p) with its own tools and models; read-only unless the session is in edit mode.",
            string.Empty, Runner: ExternalRunner.Claude),
        new(ExternalRunner.Agy,
            "Delegate the task to Antigravity (agy -p) with its own tools and models; read-only unless the session is in edit mode.",
            string.Empty, Runner: ExternalRunner.Agy)
    ];

    private AgentTypeCatalog(IEnumerable<AgentTypeDefinition> entries)
    {
        Entries = Array.AsReadOnly(entries.OrderBy(e => e.Name, StringComparer.Ordinal).ToArray());
        Text = "Available agent types\n" + string.Join("\n", Entries.Select(e =>
            $"- {JsonSerializer.Serialize(e.Name, Json)}: {JsonSerializer.Serialize(e.Description, Json)}" +
            (e.Runner is null ? "" : $" (runner {e.Runner}: model and effort are {e.Runner}'s own values, not profile names)")));
    }

    public static AgentTypeCatalog Default { get; } = new([Reviewer]);
    public IReadOnlyList<AgentTypeDefinition> Entries { get; }
    public string Text { get; }

    public AgentTypeDefinition? Find(string name)
    {
        return Entries.FirstOrDefault(e => e.Name == name);
    }

    /// <summary>
    ///     Reports <c>tools</c> and <c>skills</c> names that match no supplied tool or skill (ordinal, like the
    ///     runtime allow-lists). Advisory only: definitions are never dropped or altered.
    /// </summary>
    public void WarnUnknownReferences(IEnumerable<string> toolNames, IEnumerable<string> skillNames, Action<string>? warning)
    {
        ArgumentNullException.ThrowIfNull(toolNames);
        ArgumentNullException.ThrowIfNull(skillNames);

        if (warning is null) return;
        var tools = new HashSet<string>(toolNames, StringComparer.Ordinal);
        var skills = new HashSet<string>(skillNames, StringComparer.Ordinal);

        // A runner type's lists are ignored, and Read already warned about them.
        foreach (var entry in Entries.Where(e => e.Runner is null))
        {
            var where = $"agent type '{entry.Name}' at {entry.FilePath ?? entry.Name}";
            foreach (var tool in Unknown(entry.Tools, tools))
                Emit($"warning: {where}: unknown tool '{tool}' never matches the case-sensitive tools allow-list");

            foreach (var skill in Unknown(entry.Skills, skills))
                Emit($"warning: {where}: unknown skill '{skill}' is omitted from its skill catalog");
        }

        void Emit(string message)
        {
            warning(message.ReplaceLineEndings(" "));
        }

        static IEnumerable<string> Unknown(IReadOnlyList<string>? names, HashSet<string> known)
        {
            return (names ?? []).Where(n => !known.Contains(n)).Distinct(StringComparer.Ordinal);
        }
    }

    /// <param name="resolveExecutable">
    ///     Finds a runner's binary; the built-in <c>claude</c> and <c>agy</c> types are added
    ///     only for a binary it finds. Defaults to <see cref="ExternalRunner.DefaultResolver" />.
    /// </param>
    public static AgentTypeCatalog Discover(string projectRoot, Settings? settings = null,
        string? userHomeOverride = null, Action<string>? warning = null, Func<string, string?>? resolveExecutable = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        var home = userHomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var claude = settings?.Claude?.Agents ?? true;
        var roots = new List<string> { Path.Combine(projectRoot, ".agents", "agents") };
        if (claude) roots.Add(Path.Combine(projectRoot, ".claude", "agents"));
        roots.Add(Path.Combine(home, ".agents", "agents"));
        if (claude) roots.Add(Path.Combine(home, ".claude", "agents"));
        var entries = new Dictionary<string, AgentTypeDefinition>(StringComparer.Ordinal);
        foreach (var root in roots) Visit(root, entries, settings, warning);
        entries.TryAdd(Reviewer.Name, Reviewer);
        resolveExecutable ??= ExternalRunner.DefaultResolver;
        foreach (var runnerType in RunnerTypes)
            if (resolveExecutable(runnerType.Runner!) is not null)
                entries.TryAdd(runnerType.Name, runnerType);

        return new AgentTypeCatalog(entries.Values);
    }

    private static void Visit(string root, Dictionary<string, AgentTypeDefinition> entries,
        Settings? settings, Action<string>? warning)
    {
        string[] paths;
        try
        {
            var attributes = File.GetAttributes(root);

            if ((attributes & FileAttributes.ReparsePoint) != 0) return;

            if ((attributes & FileAttributes.Directory) == 0) throw new IOException("agent root is not a directory");
            paths = Directory.GetFileSystemEntries(root).Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn(warning, root, ex.Message);

            return;
        }

        foreach (var path in paths)
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if ((attributes & FileAttributes.ReparsePoint) == 0) Visit(path, entries, settings, warning);
                }
                else if (Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase))
                {
                    var definition = Read(path, settings, warning);
                    entries.TryAdd(definition.Name, definition);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or YamlException or FormatException or DecoderFallbackException)
            {
                Warn(warning, path, ex.Message);
            }
    }

    private static AgentTypeDefinition Read(string path, Settings? settings, Action<string>? warning)
    {
        // Avoid opening empty files and special files such as named pipes.
        if (new FileInfo(path).Length == 0) throw new FormatException("empty agent definition");
        var source = File.ReadAllText(path, Utf8);
        var match = Frontmatter.Match(source);

        if (!match.Success) throw new FormatException("missing or unclosed YAML frontmatter");
        var yaml = new YamlStream();
        yaml.Load(new StringReader(match.Groups["header"].Value));

        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode mapping)
            throw new FormatException("frontmatter must be a YAML mapping");

        string Scalar(YamlNode node, string key)
        {
            if (node is not YamlScalarNode s || string.IsNullOrWhiteSpace(s.Value) ||
                s.Tag == "tag:yaml.org,2002:null" ||
                (s.Tag != "tag:yaml.org,2002:str" && s.Style == ScalarStyle.Plain && s.Value is "~" or "null" or "Null" or "NULL"))
                throw new FormatException($"'{key}' must be a nonblank scalar");

            return s.Value;
        }

        string? Optional(string key)
        {
            return mapping.Children.TryGetValue(new YamlScalarNode(key), out var node)
                ? Scalar(node, key)
                : null;
        }

        string Required(string key)
        {
            return Optional(key) ?? throw new FormatException($"missing '{key}'");
        }

        IReadOnlyList<string>? List(string key, bool commaList = false)
        {
            if (!mapping.Children.TryGetValue(new YamlScalarNode(key), out var node)) return null;
            string[] values;
            if (node is YamlSequenceNode sequence)
            {
                values = sequence.Children.Select(n => Scalar(n, key)).ToArray();
            }
            else if (commaList && node is YamlScalarNode)
            {
                values = Scalar(node, key).Split(',').Select(s => s.Trim()).ToArray();

                if (values.Any(string.IsNullOrWhiteSpace)) throw new FormatException($"'{key}' must contain nonblank names");
            }
            else
            {
                throw new FormatException($"'{key}' must be a YAML sequence" + (commaList ? " or comma-separated scalar" : ""));
            }

            return Array.AsReadOnly(values);
        }

        string name = Required("name"), description = Required("description");
        string? mode = Optional("mode"), permissionMode = Optional("permissionMode"), context = Optional("context");

        if (mode is not null && mode is not ("ask" or "plan" or "edit")) throw new FormatException("invalid mode; expected ask, plan or edit");
        if (context is not null && context is not ("fresh" or "fork")) throw new FormatException("invalid context; expected fresh or fork");
        mode ??= permissionMode is null ? null : permissionMode == "plan" ? "plan" : "edit";
        var runner = Optional("runner");

        if (runner is not null && !ExternalRunner.IsKnown(runner))
            throw new FormatException($"runner must be {ExternalRunner.Claude} or {ExternalRunner.Agy}");

        var tools = List("tools", true);
        var skills = List("skills");
        var model = Optional("model");
        if (runner is not null)
        {
            if (tools is not null || skills is not null)
                warning?.Invoke($"warning: agent type '{name}' at {Path.GetFullPath(path)}: tools and skills are ignored for the {runner} runner");

            // A runner's model is the CLI's own model name, passed through as given.
        }
        else if (model is not null)
        {
            var canonical = settings?.Profiles?.Keys.FirstOrDefault(k => string.Equals(k, model, StringComparison.OrdinalIgnoreCase));
            if (canonical is null) Warn(warning, path, $"unknown model profile '{model}'; ignoring model default");
            model = canonical;
        }

        return new AgentTypeDefinition(name, description, source[match.Length..], Path.GetFullPath(path), tools, model,
            mode, permissionMode, List("writeScope"), context, skills, Optional("effort"), runner);
    }

    private static void Warn(Action<string>? warning, string path, string reason)
    {
        warning?.Invoke($"warning: cannot discover agent at {path}: {reason.ReplaceLineEndings(" ")}");
    }
}