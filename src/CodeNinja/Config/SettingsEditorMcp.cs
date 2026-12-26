using System.Text.Json.Nodes;

namespace CodeNinja.Config;

public sealed record McpServerEntry(string Name, McpServerSettings Definition, string Source);

public sealed record McpServerChange(string Name, string Path, string? OverriddenBy, string? SkippedBy = null);

public sealed partial class SettingsEditor
{
    // .mcp.json takes precedence over every settings layer but is read-only to the editor.
    private const string _ProjectMcpSource = ".mcp.json";

    private string ProjectMcpPath => Path.Combine(_projectRoot, ".mcp.json");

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

    // The change is already saved. An unreadable layer must not turn it into a failed edit.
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

    private ProjectMcpSettings ApplyProjectMcp(McpSettings? layered, TextWriter warnings)
    {
        try
        {
            return Restricted
                ? new ProjectMcpSettings(layered, new HashSet<string>(), new HashSet<string>(), [])
                : SettingsLoader.ApplyProjectMcpFile(layered, _projectRoot, warnings);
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
