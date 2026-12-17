using System.Text;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CodeNinja.Agents;

/// <summary>A frozen reusable agent definition. Null lists are unrestricted; empty lists allow nothing.</summary>
/// <param name="Runner">
///     An external CLI (<see cref="ExternalRunner.Claude" />, <see cref="ExternalRunner.Agy" />,
///     <see cref="ExternalRunner.Codex" /> or <see cref="ExternalRunner.Opencode" />) that
///     runs this type instead of a child session; its <see cref="Model" /> and <see cref="Effort" /> are passed to the CLI
///     verbatim, <see cref="Skills" /> is ignored, and so is <see cref="Tools" />, except by <c>claude</c>, which gets it
///     as <c>--tools</c>. It is the effective runner, after <c>agents.runners</c>.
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
    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly AgentTypeDefinition _explorer = new(
        "explorer",
        "Explore the codebase read-only and return a concise summary with file paths and line numbers.",
        "You are a read-only codebase explorer. Search and read the relevant files to answer the delegated question, then return a concise summary with exact file paths, symbols and line numbers so the parent does not need to re-read them. Do not modify files; respect the supplied mode and write scope; you cannot delegate further.",
        Mode: "ask",
        Context: "fresh");

    private static readonly AgentTypeDefinition _reviewer = new(
        "reviewer",
        "Independently review a change for correctness, risks and missing verification.",
        "You are an independent reviewer. Inspect the delegated change and report actionable findings with evidence. Respect the supplied mode and write scope; you cannot delegate further.",
        Mode: "ask",
        Context: "fresh");

    private static readonly AgentTypeDefinition[] _builtIns = [_explorer, _reviewer];

    private AgentTypeCatalog(IEnumerable<AgentTypeDefinition> entries, string? defaultRunner = null)
    {
        Entries = Array.AsReadOnly(entries.OrderBy(e => e.Name, StringComparer.Ordinal).ToArray());
        DefaultRunner = defaultRunner;
        Text = "Available agent types\n" + string.Join("\n", Entries.Select(e =>
            $"- {JsonText.Quote(e.Name)}: {JsonText.Quote(e.Description)}" +
            (e.Runner is null ? "" : $" (runner {e.Runner}: model and effort are {e.Runner}'s own values, not profile names)")));

        if (defaultRunner is not null)
        {
            Text += $"\nCalls without subagent_type run in {defaultRunner}: model and effort are {defaultRunner}'s own values, not profile names";
        }
    }

    public static AgentTypeCatalog Default { get; } = new(_builtIns);
    public IReadOnlyList<AgentTypeDefinition> Entries { get; }
    public string Text { get; }

    /// <summary>
    ///     The external CLI that runs a call without <c>subagent_type</c>, from the <c>agents.runners</c> entry <c>*</c>;
    ///     null runs a CodeNinja child.
    /// </summary>
    public string? DefaultRunner { get; }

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

        if (warning is null)
        {
            return;
        }

        var tools = new HashSet<string>(toolNames, StringComparer.Ordinal);
        var skills = new HashSet<string>(skillNames, StringComparer.Ordinal);

        // A runner type's lists are not CodeNinja's: claude's tools are Claude Code's own names, and Read already warned
        // about the ignored ones.
        foreach (var entry in Entries.Where(e => e.Runner is null))
        {
            var where = $"agent type '{entry.Name}' at {entry.FilePath ?? entry.Name}";
            foreach (var tool in Unknown(entry.Tools, tools))
            {
                Emit($"warning: {where}: unknown tool '{tool}' never matches the case-sensitive tools allow-list");
            }

            foreach (var skill in Unknown(entry.Skills, skills))
            {
                Emit($"warning: {where}: unknown skill '{skill}' is omitted from its skill catalog");
            }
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

    /// <remarks>
    ///     <c>agents.runners</c> in <paramref name="settings" /> forces types onto a runtime (see <see cref="AgentsSettings" />).
    ///     A type whose runtime changes loses its <c>model</c> and <c>effort</c>. Only <c>explorer</c> and <c>reviewer</c> are
    ///     built in: an agent CLI is reached through its harness profile (<c>model</c> naming it) or a type with a <c>runner</c>.
    /// </remarks>
    public static AgentTypeCatalog Discover(
        string projectRoot,
        Settings? settings = null,
        string? userHomeOverride = null,
        Action<string>? warning = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        var home = userHomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var claude = settings?.Claude?.Agents ?? true;
        var roots = new List<string> { Path.Combine(projectRoot, ".agents", "agents") };
        if (claude)
        {
            roots.Add(Path.Combine(projectRoot, ".claude", "agents"));
        }

        roots.Add(Path.Combine(home, ".agents", "agents"));
        if (claude)
        {
            roots.Add(Path.Combine(home, ".claude", "agents"));
        }

        // Names match ordinally whatever comparer the settings' map was built with.
        var runners = settings?.Agents?.Runners is { Count: > 0 } map
            ? new Dictionary<string, string>(map, StringComparer.Ordinal)
            : null;

        var entries = new Dictionary<string, AgentTypeDefinition>(StringComparer.Ordinal);

        foreach (var root in roots)
        {
            DefinitionFiles.Walk(
                root,
                "agent root is not a directory",
                path => Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase),
                path =>
                {
                    var definition = Read(path, settings, runners, warning);
                    entries.TryAdd(definition.Name, definition);
                },
                (path, reason) => Warn(warning, path, reason));
        }

        foreach (var builtIn in _builtIns)
        {
            entries.TryAdd(builtIn.Name, builtIn);
        }

        return runners is null ? new AgentTypeCatalog(entries.Values) : ForceBuiltIns(entries, runners, warning);
    }

    /// <summary>
    ///     Applies <c>agents.runners</c> to the built-in types (<c>explorer</c> and <c>reviewer</c>), since discovered types
    ///     were forced as they were read: each runs on its forced runtime. A name that matches no type is reported.
    /// </summary>
    private static AgentTypeCatalog ForceBuiltIns(Dictionary<string, AgentTypeDefinition> entries, Dictionary<string, string> runners, Action<string>? warning)
    {
        foreach (var name in runners.Keys.Where(n => n != AgentsSettings.AllTypes && !entries.ContainsKey(n)).Order(StringComparer.Ordinal))
        {
            warning?.Invoke($"warning: agents.runners names agent type '{name}', which was not found".ReplaceLineEndings(" "));
        }

        foreach (var builtIn in _builtIns)
        {
            if (ReferenceEquals(entries[builtIn.Name], builtIn))
            {
                entries[builtIn.Name] = builtIn with { Runner = EffectiveRunner(runners, builtIn.Name, null) };
            }
        }

        return new AgentTypeCatalog(entries.Values, EffectiveRunner(runners, AgentsSettings.AllTypes, null));
    }

    /// <summary>
    ///     The runner a type named <paramref name="name" /> runs on: its own <c>agents.runners</c> entry, else the
    ///     <c>*</c> entry, else <paramref name="own" />, its own <c>runner</c>. Null is a CodeNinja child.
    /// </summary>
    private static string? EffectiveRunner(Dictionary<string, string>? runners, string name, string? own)
    {
        if (runners is null || (!runners.TryGetValue(name, out var forced) && !runners.TryGetValue(AgentsSettings.AllTypes, out forced)))
        {
            return own;
        }

        return forced == AgentsSettings.CodeNinjaRunner ? null : forced;
    }

    private static AgentTypeDefinition Read(string path, Settings? settings, Dictionary<string, string>? runners, Action<string>? warning)
    {
        // Avoid opening empty files and special files such as named pipes.
        if (new FileInfo(path).Length == 0)
        {
            throw new FormatException("empty agent definition");
        }

        var source = File.ReadAllText(path, _utf8);
        var split = Frontmatter.Split(source);

        if (split.Status != FrontmatterStatus.Found)
        {
            throw new FormatException("missing or unclosed YAML frontmatter");
        }

        var declared = new DeclaredAgentType(Frontmatter.Mapping(split.Header));
        var model = declared.Model;
        var effort = declared.Effort;
        var effective = EffectiveRunner(runners, declared.Name, declared.Runner);
        if (effective != declared.Runner)
        {
            WarnIgnoredFields(declared, effective, path, warning);
            WarnRefusedFields(declared, effective, path, warning);
            model = null;
            effort = null;
        }
        else if (declared.Runner is not null)
        {
            // claude applies the tools allow-list itself (--tools), so it ignores only the skills.
            var claude = declared.Runner == ExternalRunner.Claude;
            if (declared.Skills is not null || (declared.Tools is not null && !claude))
            {
                warning?.Invoke($"warning: agent type '{declared.Name}' at {Path.GetFullPath(path)}: " +
                                $"{(claude ? "skills are" : "tools and skills are")} ignored for the {declared.Runner} runner");
            }

            // A runner's model is the CLI's own model name, passed through as given.
        }
        else if (model is not null)
        {
            model = CanonicalProfile(model, settings, path, warning);
        }

        return new AgentTypeDefinition(
            declared.Name,
            declared.Description,
            source[(int)split.BodyStart..],
            Path.GetFullPath(path),
            declared.Tools,
            model,
            declared.Mode,
            declared.PermissionMode,
            declared.WriteScope,
            declared.Context,
            declared.Skills,
            effort,
            effective);
    }

    /// <summary>Warns about the fields that a type forced onto another runtime ignores.</summary>
    private static void WarnIgnoredFields(DeclaredAgentType declared, string? effective, string path, Action<string>? warning)
    {
        // The model and effort name values of the type's own runtime, so they mean nothing to the forced one.
        // A CLI also ignores the skills that a CodeNinja child would apply, and every CLI but claude (--tools) the tools.
        var ignored = new[]
        {
            declared.Model is null ? null : "model",
            declared.Effort is null ? null : "effort",
            effective is null or ExternalRunner.Claude || declared.Tools is null ? null : "tools",
            effective is null || declared.Skills is null ? null : "skills"
        }.OfType<string>().ToArray();
        if (ignored.Length > 0)
        {
            warning?.Invoke($"warning: agent type '{declared.Name}' at {Path.GetFullPath(path)}: agents.runners runs it in " +
                            $"{effective ?? AgentsSettings.CodeNinjaRunner}, so its {Enumeration(ignored)}" +
                            (ignored is ["model"] or ["effort"] ? " is ignored" : " are ignored"));
        }
    }

    /// <summary>Warns about the fields that the CLI a type is forced onto refuses.</summary>
    private static void WarnRefusedFields(DeclaredAgentType declared, string? effective, string path, Action<string>? warning)
    {
        // The CLI refuses these on every call (fork) or every edit-mode call (writeScope), so say so now.
        var refused = new[]
        {
            effective is null || declared.Context != "fork" ? null : "its fork context",
            effective is null || declared.WriteScope is null ? null : "its writeScope in edit mode"
        }.OfType<string>().ToArray();
        if (refused.Length > 0)
        {
            warning?.Invoke($"warning: agent type '{declared.Name}' at {Path.GetFullPath(path)}: agents.runners runs it in {effective}, which refuses {string.Join(" and ", refused)}");
        }
    }

    /// <summary>The names as English prose: <c>a</c>, <c>a and b</c>, <c>a, b and c</c>.</summary>
    private static string Enumeration(string[] names)
    {
        return names.Length == 1 ? names[0] : $"{string.Join(", ", names[..^1])} and {names[^1]}";
    }

    /// <summary>The configured profile name that <paramref name="model" /> names, ignoring case; null (with a warning) when none does.</summary>
    private static string? CanonicalProfile(string model, Settings? settings, string path, Action<string>? warning)
    {
        var canonical = settings is null ? null : ProfileResolver.Find(settings, model)?.Name;
        if (canonical is null)
        {
            Warn(warning, path, $"unknown model profile '{model}'; ignoring model default");
        }

        return canonical;
    }

    private static void Warn(Action<string>? warning, string path, string reason)
    {
        warning?.Invoke($"warning: cannot discover agent at {path}: {reason.ReplaceLineEndings(" ")}");
    }

    /// <summary>
    ///     The fields an agent definition's frontmatter declares, read and checked in a fixed order so that the first
    ///     problem is the one reported. <see cref="Mode" /> defaults from <see cref="PermissionMode" />.
    /// </summary>
    private sealed class DeclaredAgentType
    {
        private readonly YamlMappingNode _mapping;

        public DeclaredAgentType(YamlMappingNode mapping)
        {
            _mapping = mapping;
            Name = Required("name");
            Description = Required("description");
            var mode = Optional("mode");
            PermissionMode = Optional("permissionMode");
            Context = Optional("context");

            if (mode is not null && mode is not ("ask" or "plan" or "edit"))
            {
                throw new FormatException("invalid mode; expected ask, plan or edit");
            }

            if (Context is not null && Context is not ("fresh" or "fork"))
            {
                throw new FormatException("invalid context; expected fresh or fork");
            }

            Mode = mode ?? PermissionMode switch
            {
                null => null,
                "plan" => "plan",
                _ => "edit"
            };
            Runner = Optional("runner");

            if (Runner is not null && !ExternalRunner.IsKnown(Runner))
            {
                throw new FormatException($"runner must be {ExternalRunner.Claude}, {ExternalRunner.Agy}, {ExternalRunner.Codex} or {ExternalRunner.Opencode}");
            }

            Tools = List("tools", commaList: true);
            Skills = List("skills");
            Model = Optional("model");
            WriteScope = List("writeScope");
            Effort = Optional("effort");
        }

        public string Name { get; }
        public string Description { get; }
        public string? Mode { get; }
        public string? PermissionMode { get; }
        public string? Context { get; }

        /// <summary>The type's own <c>runner</c>, before <c>agents.runners</c>.</summary>
        public string? Runner { get; }

        public IReadOnlyList<string>? Tools { get; }
        public IReadOnlyList<string>? Skills { get; }
        public string? Model { get; }
        public IReadOnlyList<string>? WriteScope { get; }
        public string? Effort { get; }

        private static string Scalar(YamlNode node, string key)
        {
            if (node is not YamlScalarNode s
                || string.IsNullOrWhiteSpace(s.Value)
                || s.Tag == "tag:yaml.org,2002:null"
                || (s.Tag != "tag:yaml.org,2002:str" && s.Style == ScalarStyle.Plain && s.Value is "~" or "null" or "Null" or "NULL"))
            {
                throw new FormatException($"'{key}' must be a nonblank scalar");
            }

            return s.Value;
        }

        private string? Optional(string key)
        {
            return _mapping.Children.TryGetValue(new YamlScalarNode(key), out var node)
                ? Scalar(node, key)
                : null;
        }

        private string Required(string key)
        {
            return Optional(key) ?? throw new FormatException($"missing '{key}'");
        }

        private IReadOnlyList<string>? List(string key, bool commaList = false)
        {
            if (!_mapping.Children.TryGetValue(new YamlScalarNode(key), out var node))
            {
                return null;
            }

            string[] values;
            if (node is YamlSequenceNode sequence)
            {
                values = sequence.Children.Select(n => Scalar(n, key)).ToArray();
            }
            else if (commaList && node is YamlScalarNode)
            {
                values = Scalar(node, key).Split(',').Select(s => s.Trim()).ToArray();

                if (values.Any(string.IsNullOrWhiteSpace))
                {
                    throw new FormatException($"'{key}' must contain nonblank names");
                }
            }
            else
            {
                throw new FormatException($"'{key}' must be a YAML sequence" + (commaList ? " or comma-separated scalar" : ""));
            }

            return Array.AsReadOnly(values);
        }
    }
}
