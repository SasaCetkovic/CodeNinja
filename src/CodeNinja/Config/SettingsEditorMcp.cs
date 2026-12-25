using System.Text.Json.Nodes;

namespace CodeNinja.Config;

/// <summary>
///     One MCP server in effect: its name as the loader spells it (the lowest defining layer's spelling), the definition
///     that applies, and where that definition comes from: <c>user</c>, <c>project</c>, <c>local</c> or <c>.mcp.json</c>.
/// </summary>
public sealed record McpServerEntry(string Name, McpServerSettings Definition, string Source);

/// <summary>
///     A saved <c>mcp add</c> or <c>mcp remove</c>: the server name as given, the file written, and the file whose
///     definition of that name applies instead (<c>.mcp.json</c>, else after an add a higher layer, after a remove any
///     other layer), or null when none does or another file cannot be read. <c>SkippedBy</c> is the <c>.mcp.json</c> path
///     when that file skips its own server of that name for an unknown key, so no server of that name is configured.
/// </summary>
public sealed record McpServerChange(string Name, string Path, string? OverriddenBy, string? SkippedBy = null);

/// <summary>
///     <c>mcp.servers</c> in the CodeNinja settings files (<c>codeninja mcp</c> and <c>/mcp</c>): lists the servers in
///     effect, and adds or removes one whole definition in one file under the rules of <c>/config</c>: the target is
///     validated first, every other key is kept, <c>mcp</c>, <c>servers</c> and server names match ignoring case, and the
///     validated temporary file replaces the target atomically. An existing definition is never edited in place, and
///     <c>.mcp.json</c> is only read.
/// </summary>
public sealed partial class SettingsEditor
{
    /// <summary>The source label of a server that the project's <c>.mcp.json</c> defines.</summary>
    private const string _ProjectMcpSource = ".mcp.json";

    private string ProjectMcpPath => Path.Combine(_projectRoot, ".mcp.json");

    /// <summary>
    ///     The MCP servers the next start configures (the user, project and local files merged, then <c>.mcp.json</c> over
    ///     them, as <see cref="SettingsLoader.Load" /> does), sorted by name. The loader's warning for each <c>.mcp.json</c>
    ///     server it skips for an unknown key goes to <paramref name="warnings" />, as at a session start.
    /// </summary>
    /// <exception cref="SettingsEditException">A file cannot be read or fails validation.</exception>
    public IReadOnlyList<McpServerEntry> McpServers(TextWriter? warnings = null)
    {
        var layers = ReadLayers();
        var (mcp, native, _, _) = ApplyProjectMcp(Merge(layers).Mcp, warnings ?? TextWriter.Null);
        var entries = new List<McpServerEntry>();
        foreach (var (name, definition) in mcp?.Servers ?? Enumerable.Empty<KeyValuePair<string, McpServerSettings>>())
        {
            entries.Add(new McpServerEntry(name, definition, McpSource(name, native, layers)));
        }

        return entries
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    ///     Adds <paramref name="definition" /> as <c>mcp.servers.&lt;name&gt;</c> in the file of <paramref name="target" />,
    ///     creating the file and its folder when missing. It writes <c>type</c>, <c>command</c>, <c>args</c>, <c>env</c>,
    ///     <c>url</c> and <c>headers</c>, those that are set and non-empty.
    /// </summary>
    /// <exception cref="SettingsEditException">
    ///     The file already defines the name (ignoring case), or it cannot be read,
    ///     validated or written; the file is unchanged.
    /// </exception>
    public McpServerChange AddMcpServer(SettingsLayer target, string name, McpServerSettings definition)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(definition);
        var subject = DisplayText.Safe(name);
        var path = TargetPath("add", subject, target);
        var text = Edit("add", subject, path, ["mcp", "servers", name], root =>
        {
            var servers = ChildObject(ChildObject(root, "mcp", subject), "servers", subject);

            if (Matches(servers, name).Any())
            {
                throw new SettingsEditException($"cannot add {subject}: already defined in {DisplayText.Safe(path)}; remove it first");
            }

            servers[name] = ServerNode(definition);
        });

        Write("add", subject, path, text, null);

        return McpChange(target, name, path, removed: false);
    }

    /// <summary>
    ///     Removes <c>mcp.servers.&lt;name&gt;</c>, matched ignoring case, from the file of <paramref name="target" />, then
    ///     <c>servers</c> and <c>mcp</c> when that leaves them empty.
    /// </summary>
    /// <exception cref="SettingsEditException">
    ///     The file does not define the name (the message adds each other file that
    ///     does), or it cannot be read, validated or written; the file is unchanged.
    /// </exception>
    public McpServerChange RemoveMcpServer(SettingsLayer target, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var subject = DisplayText.Safe(name);
        var path = TargetPath("remove", subject, target);

        if (!File.Exists(path))
        {
            throw NotDefined(target, name, path);
        }

        string[] keyPath = ["mcp", "servers", name];
        var text = Edit("remove", subject, path, keyPath, root =>
        {
            if (!RemoveValue(root, keyPath))
            {
                throw NotDefined(target, name, path);
            }
        });

        Write("remove", subject, path, text, null);

        return McpChange(target, name, path, removed: true);
    }

    /// <summary>The object named <paramref name="name" /> (ignoring case, the last of repeated names), created when missing.</summary>
    private static JsonObject ChildObject(JsonObject parent, string name, string subject)
    {
        if (LastMatch(parent, name) is not { } existing)
        {
            var created = new JsonObject();
            parent[name] = created;

            return created;
        }

        return parent[existing] as JsonObject
               ?? throw new SettingsEditException($"cannot add {subject}: '{DisplayText.Safe(existing)}' is not an object");
    }

    private static JsonObject ServerNode(McpServerSettings definition)
    {
        var node = new JsonObject { ["type"] = definition.Type ?? (definition.Url is null ? "stdio" : "http") };
        if (definition.Command is { } command)
        {
            node["command"] = command;
        }

        if (definition.Args is { Count: > 0 } args)
        {
            node["args"] = new JsonArray(args.Select(arg => (JsonNode?)arg).ToArray());
        }

        if (definition.Env is { Count: > 0 } env)
        {
            node["env"] = StringMap(env);
        }

        if (definition.Url is { } url)
        {
            node["url"] = url;
        }

        if (definition.Headers is { Count: > 0 } headers)
        {
            node["headers"] = StringMap(headers);
        }

        return node;
    }

    private static JsonObject StringMap(Dictionary<string, string> values)
    {
        var map = new JsonObject();
        foreach (var (key, value) in values)
        {
            map[key] = value;
        }

        return map;
    }

    private SettingsEditException NotDefined(SettingsLayer target, string name, string path)
    {
        var others = string.Concat(FilesDefining(name, target).Select(other => $"; defined in {DisplayText.Safe(other)}"));

        return new SettingsEditException($"cannot remove {DisplayText.Safe(name)}: not defined in {DisplayText.Safe(path)}{others}");
    }

    /// <summary>
    ///     Every settings file but <paramref name="except" />'s, then <c>.mcp.json</c>, that defines the name; none
    ///     when a file cannot be read.
    /// </summary>
    private IReadOnlyList<string> FilesDefining(string name, SettingsLayer except)
    {
        try
        {
            var paths = ReadLayers()
                .Where(layer => layer.Kind != except && Defines(layer.Settings.Mcp, name))
                .Select(layer => layer.Path)
                .ToList();

            var (_, native, skipped, _) = ApplyProjectMcp(null, TextWriter.Null);
            if (native.Contains(name) || skipped.Contains(name))
            {
                paths.Add(ProjectMcpPath);
            }

            return paths;
        }
        catch (SettingsEditException)
        {
            return [];
        }
    }

    /// <summary>
    ///     The saved change, with what decides <paramref name="name" /> at the next start instead of the target: a valid
    ///     <c>.mcp.json</c> definition, or <c>.mcp.json</c> skipping its own server of that name; else the highest layer
    ///     that still defines it, above <paramref name="target" /> after an add and any other layer after a remove. Neither is
    ///     named when a file cannot be read, since the change itself is saved by then.
    /// </summary>
    private McpServerChange McpChange(SettingsLayer target, string name, string path, bool removed)
    {
        try
        {
            var (_, native, skipped, _) = ApplyProjectMcp(null, TextWriter.Null);

            if (native.Contains(name))
            {
                return new McpServerChange(name, path, ProjectMcpPath);
            }

            if (skipped.Contains(name))
            {
                return new McpServerChange(name, path, null, ProjectMcpPath);
            }

            var overriddenBy = ReadLayers()
                .Where(layer => (removed ? layer.Kind != target : layer.Kind > target) && Defines(layer.Settings.Mcp, name))
                .Select(layer => layer.Path)
                .LastOrDefault();

            return new McpServerChange(name, path, overriddenBy);
        }
        catch (SettingsEditException)
        {
            return new McpServerChange(name, path, null);
        }
    }

    /// <summary>
    ///     <see cref="SettingsLoader.ApplyProjectMcpFile" /> for this project, its skip warnings written to
    ///     <paramref name="warnings" />.
    /// </summary>
    /// <exception cref="SettingsEditException"><c>.mcp.json</c> cannot be read or fails validation.</exception>
    private ProjectMcpSettings ApplyProjectMcp(McpSettings? layered, TextWriter warnings)
    {
        try
        {
            return SettingsLoader.ApplyProjectMcpFile(layered, _projectRoot, warnings);
        }
        catch (SettingsValidationException ex)
        {
            throw new SettingsEditException(ex.Message);
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            throw new SettingsEditException($"cannot read '{DisplayText.Safe(ProjectMcpPath)}': {DisplayText.Safe(ex.Message)}");
        }
    }

    /// <summary>
    ///     Where the definition of <paramref name="name" /> in effect comes from: <c>.mcp.json</c> when it defines the name,
    ///     else the highest layer that does, else the defaults.
    /// </summary>
    private static string McpSource(string name, IReadOnlySet<string> native, IEnumerable<Layer> layers)
    {
        if (native.Contains(name))
        {
            return _ProjectMcpSource;
        }

        return layers.LastOrDefault(layer => Defines(layer.Settings.Mcp, name)) is { } layer ? LayerLabel(layer.Kind) : "default";
    }

    private static bool Defines(McpSettings? mcp, string name)
    {
        return mcp?.Servers?.Keys.Any(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static string LayerLabel(SettingsLayer layer)
    {
        return layer.ToString().ToLowerInvariant();
    }
}
