using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Config;

/// <summary>A settings file as one read gave it: its validated settings, its text and its root element.</summary>
/// <param name="Raw">The root object; the default element when the reader did not keep it.</param>
public sealed record SettingsFile(Settings Settings, string Text, JsonElement Raw);

/// <summary>
///     The MCP settings with the project's <c>.mcp.json</c> applied (see <see cref="SettingsLoader.ApplyProjectMcpFile" />),
///     the names of the file's valid servers, the names it skips for an unknown key, and those keys, in file order.
/// </summary>
internal sealed record ProjectMcpSettings(
    McpSettings? Mcp,
    IReadOnlySet<string> Native,
    IReadOnlySet<string> Skipped,
    IReadOnlyList<McpUnknownKey> UnknownKeys);

/// <summary>A <c>.mcp.json</c> server skipped for a key CodeNinja does not read: the names as they are shown.</summary>
internal sealed record McpUnknownKey(string Server, string Key, string File);

/// <summary>
///     Loads and merges layered settings files with XDG path resolution, strict validation, and the merge rules of <see cref="MergeSettings" />.
///     <see cref="Load" /> logs what it ignores (<c>settings-warning</c>, <c>mcp</c>, <c>hook</c>) and, at <c>Debug</c>,
///     each file it reads; its static members read, validate and merge files without logging.
/// </summary>
public sealed class SettingsLoader(ILogger<SettingsLoader> logger)
{
    /// <summary>The <c>reason</c> of a <c>settings-warning</c> record for a key only user settings may set.</summary>
    private const string _UserSettingsOnlyReason = "user-settings-only";

    private static readonly FrozenSet<string> _mcpServerKeys = new[]
    {
        "command", "url", "type", "access", "args", "env", "headers", "readOnlyHint", "tools"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     Loads the resolved settings for a project repository.
    ///     Precedence: CLI flags > project local > project > user XDG > defaults.
    ///     Concatenates hooks in precedence order, positioning each .claude layer directly below its CodeNinja counterpart.
    ///     Project layers may only turn Jev off: their <c>jev.enabled: true</c>, <c>jev.&lt;point&gt;.enabled: true</c> and
    ///     non-empty <c>jev.apiKey</c> are ignored with a stderr warning and a <c>settings-warning</c> diagnostics record, and
    ///     so is their whole <c>logging</c> section, which only user settings may set.
    /// </summary>
    public Settings Load(
        string projectRoot,
        Settings? cliOverrides = null,
        string? xdgConfigHomeOverride = null,
        string? userHomeOverride = null,
        TextWriter? stderr = null)
    {
        // 1. Built-in defaults
        var settings = DefaultSettings.Get();

        // 2. Discover CodeNinja layers
        var userConfigPath = ResolveUserConfigPath(xdgConfigHomeOverride, userHomeOverride);
        var userSettings = LoadIfExists(userConfigPath);
        var projectConfigPath = ResolveProjectConfigPath(projectRoot);
        var projectSettings = LoadIfExists(projectConfigPath);
        var localConfigPath = ResolveProjectConfigPath(projectRoot, local: true);
        var localSettings = LoadIfExists(localConfigPath);

        // Project layers may only lower Jev's enablement, never raise it or supply its key, and never set the operator log.
        var jevHintShown = false;
        if (projectSettings != null)
        {
            projectSettings = WithProjectRules(projectSettings, projectConfigPath, userConfigPath, ref jevHintShown, stderr);
        }

        if (localSettings != null)
        {
            localSettings = WithProjectRules(localSettings, localConfigPath, userConfigPath, ref jevHintShown, stderr);
        }

        // Determine effective claude.hooks toggle across CodeNinja tiers & CLI: the highest tier that sets it wins.
        var claudeHooksEnabled = cliOverrides?.Claude?.Hooks ??
                                 localSettings?.Claude?.Hooks ??
                                 projectSettings?.Claude?.Hooks ??
                                 userSettings?.Claude?.Hooks ??
                                 settings.Claude?.Hooks ??
                                 true;

        // Claude hook paths across tiers
        var home = userHomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // Merge in ascending precedence order (lowest to highest):
        // Each higher layer's hooks are prepended to the merged list.
        var layers = new LayerMerge(this, settings, claudeHooksEnabled, stderr);

        // Tier 6: User Claude (~/.claude/settings.json)
        layers.AddClaudeHooks(Path.Combine(home, ".claude", "settings.json"));

        // Tier 5: User XDG ($XDG_CONFIG_HOME/codeninja/settings.json)
        layers.Add(userSettings);

        // Tier 4: Project Claude (.claude/settings.json)
        layers.AddClaudeHooks(Path.Combine(projectRoot, ".claude", "settings.json"));

        // Tier 3: Project (.codeninja/settings.json)
        layers.Add(projectSettings);

        // Tier 2: Project local Claude (.claude/settings.local.json)
        layers.AddClaudeHooks(Path.Combine(projectRoot, ".claude", "settings.local.json"));

        // Tier 1: Project local (.codeninja/settings.local.json)
        layers.Add(localSettings);

        // Tier 0: CLI flags on top
        layers.Add(cliOverrides);

        var current = layers.Merged;
        CheckProfileProviders(current, [(userConfigPath, userSettings), (projectConfigPath, projectSettings), (localConfigPath, localSettings)]);
        var mcpPath = Path.Combine(projectRoot, ".mcp.json");
        var projectMcp = ApplyProjectMcpFile(current.Mcp, projectRoot, stderr);
        if (File.Exists(mcpPath))
        {
            logger.SettingsFileLoaded(mcpPath);
        }

        foreach (var (server, key, file) in projectMcp.UnknownKeys)
        {
            logger.McpUnknownKey(server, "unknown-key", key, file);
        }

        if (!ReferenceEquals(projectMcp.Mcp, current.Mcp))
        {
            current = current with { Mcp = projectMcp.Mcp };
        }

        return current;
    }

    /// <summary>
    ///     Checks, once the layers are merged, that every merged profile's <c>provider</c> is a harness or names a provider
    ///     definition of the merged <c>providers</c> map (the shipped ones or any layer's). An unknown one fails as a settings
    ///     error naming the file and <c>profiles[&lt;i&gt;].provider</c> of the profile, taken from <paramref name="files" />
    ///     (each layer's path and settings), and listing the defined names.
    /// </summary>
    /// <exception cref="SettingsValidationException">A merged profile names no defined provider.</exception>
    private static void CheckProfileProviders(Settings merged, IEnumerable<(string Path, Settings? Settings)> files)
    {
        var origins = new Dictionary<Profile, (string Path, int Index)>(ReferenceEqualityComparer.Instance);
        foreach (var (path, layer) in files)
        {
            var index = 0;
            foreach (var profile in layer?.Profiles ?? [])
            {
                origins.TryAdd(profile, (path, index++));
            }
        }

        foreach (var profile in merged.Profiles ?? [])
        {
            if (profile.IsHarness || ProfileResolver.FindProvider(merged, profile.Provider) is not null)
            {
                continue;
            }

            var (path, index) = origins.TryGetValue(profile, out var origin) ? origin : ("settings", 0);
            var defined = (merged.Providers?.Keys ?? Enumerable.Empty<string>()).Select(name => $"'{DisplayText.Safe(name)}'");

            throw new SettingsValidationException(
                path,
                $"profiles[{index}].provider",
                $"Unknown provider '{DisplayText.Safe(profile.Provider ?? "")}'; the defined providers are {string.Join(", ", defined)}, " +
                $"and the harnesses {QuotedChoices(HarnessProviders.Names)}; define it under providers.<name>");
        }
    }

    /// <summary>The validated settings file at <paramref name="path" />, or null when there is no file.</summary>
    private Settings? LoadIfExists(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var settings = LoadAndValidateSettingsFile(path);
        logger.SettingsFileLoaded(path);

        return settings;
    }

    /// <summary>
    ///     A project layer without the keys only user settings may set (<see cref="WithProjectJevBraked" />,
    ///     <see cref="WithoutProjectLogging" />), each logged as a <c>settings-warning</c> record.
    /// </summary>
    private Settings WithProjectRules(Settings settings, string filePath, string userConfigPath, ref bool jevHintShown, TextWriter? stderr)
    {
        var ignored = new List<string>();
        settings = WithProjectJevBraked(settings, filePath, userConfigPath, ref jevHintShown, stderr, ignored);
        settings = WithoutProjectLogging(settings, filePath, stderr, ignored);
        foreach (var key in ignored)
        {
            try
            {
                logger.SettingsKeyIgnored(DisplayText.Safe(filePath), key, _UserSettingsOnlyReason);
            }
            catch
            {
                // Defensive: logging failures must never break non-fatal loading
            }
        }

        return settings;
    }

    /// <summary>
    ///     The merge of <see cref="Load" />: settings layers and the hooks of Claude settings files, added in ascending
    ///     precedence order over the built-in defaults.
    /// </summary>
    private sealed class LayerMerge(SettingsLoader loader, Settings defaults, bool claudeHooksEnabled, TextWriter? stderr)
    {
        /// <summary>The defaults and every layer added so far, merged.</summary>
        public Settings Merged { get; private set; } = defaults;

        /// <summary>Merges a CodeNinja settings layer over the merged settings, when there is one.</summary>
        public void Add(Settings? layer)
        {
            if (layer != null)
            {
                Merged = MergeSettings(Merged, layer);
            }
        }

        /// <summary>
        ///     Merges the hooks of the Claude settings file at <paramref name="path" />, when <c>claude.hooks</c> is on and the
        ///     file exists. A file that cannot be read is reported and adds nothing.
        /// </summary>
        public void AddClaudeHooks(string path)
        {
            if (!claudeHooksEnabled || !File.Exists(path))
            {
                return;
            }

            if (loader.LoadClaudeHooks(path, stderr) is { } hooks)
            {
                Merged = MergeHooks(Merged, hooks);
            }
        }
    }

    /// <summary>
    ///     Applies the project's native <c>.mcp.json</c> over <paramref name="mcp" />, the MCP settings of every ordinary
    ///     layer (user, project, project local and CLI) merged. Native definitions replace complete same-name servers,
    ///     names matched ignoring case and the lower layer's spelling kept. A native server skipped for an unknown key also
    ///     removes same-name lower-layer servers, so it is absent rather than silently replaced by a fallback. Both
    ///     <see cref="Load" /> and the <c>mcp</c> listing use this one precedence rule.
    /// </summary>
    /// <returns>
    ///     <paramref name="mcp" /> itself when there is no <c>.mcp.json</c>; the names of the file's valid servers;
    ///     and the names it skips for an unknown key, so no server of that name is configured, with those keys. Both sets
    ///     ignore case, have no name in common, and are empty without the file.
    /// </returns>
    /// <exception cref="SettingsValidationException">The file is invalid.</exception>
    internal static ProjectMcpSettings ApplyProjectMcpFile(McpSettings? mcp, string projectRoot, TextWriter? stderr)
    {
        var mcpPath = Path.Combine(projectRoot, ".mcp.json");
        if (!File.Exists(mcpPath))
        {
            var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            return new ProjectMcpSettings(mcp, none, none, []);
        }

        var unknownKeys = new List<McpUnknownKey>();
        var (native, skipped) = LoadProjectMcpFileCore(mcpPath, stderr, unknownKeys);
        var names = new HashSet<string>(native.Servers?.Keys ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        return new ProjectMcpSettings(MergeMcp(RemoveMcpServers(mcp, skipped), native), names, skipped, unknownKeys);
    }

    /// <summary>
    ///     The brake-only rule for a project layer (<c>.codeninja/settings.json</c> or <c>.codeninja/settings.local.json</c>):
    ///     removes <c>jev.enabled: true</c>, every <c>jev.&lt;point&gt;.enabled: true</c> and a non-empty <c>jev.apiKey</c>,
    ///     so only user settings and the built-in defaults can turn Jev or a point on or supply the key. Each file is
    ///     normalized by presence, so a set value here means this file set it. Each removed key gets one stderr warning and one
    ///     <c>settings-warning</c> record (the key added to <paramref name="ignoredKeys" />), in the order
    ///     <c>jev.enabled</c>, <c>jev.apiKey</c>, then the points; the first ignored <c>jev.enabled: true</c> of a load also
    ///     prints a hint naming the user settings file. Disabling values (<c>false</c>, <c>"apiKey": ""</c>) pass through.
    ///     The key's value is never shown.
    /// </summary>
    internal static Settings WithProjectJevBraked(
        Settings settings,
        string filePath,
        string userConfigPath,
        ref bool hintShown,
        TextWriter? stderr,
        ICollection<string>? ignoredKeys)
    {
        var jev = settings.Jev;

        if (jev == null)
        {
            return settings;
        }

        if (jev.Enabled == true)
        {
            jev = jev with { Enabled = null };
            WarnIgnoredJevKey(filePath, "jev.enabled", "turn Jev on", stderr, ignoredKeys);
            if (!hintShown)
            {
                hintShown = true;
                WriteDisplayLine(stderr, "hint: this project recommends Jev; to turn it on, set \"jev\": { \"enabled\": true } in " +
                                         DisplayText.Safe(userConfigPath));
            }
        }

        if (!string.IsNullOrEmpty(jev.ApiKey))
        {
            jev = jev with { ApiKey = null };
            WarnIgnoredJevKey(filePath, "jev.apiKey", "set the Jev key", stderr, ignoredKeys);
        }

        // Points in DecisionPointId order: search.rerank, subagent.route, skill.hint, hook.askBrake, claude.dialog,
        // input.escalate, input.reply.
        if (jev.Search?.Rerank?.Enabled == true)
        {
            jev = jev with { Search = jev.Search with { Rerank = jev.Search.Rerank with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.search.rerank.enabled", "turn a Jev decision point on", stderr, ignoredKeys);
        }

        if (jev.Subagent?.Route?.Enabled == true)
        {
            jev = jev with { Subagent = jev.Subagent with { Route = jev.Subagent.Route with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.subagent.route.enabled", "turn a Jev decision point on", stderr, ignoredKeys);
        }

        if (jev.Skill?.Hint?.Enabled == true)
        {
            jev = jev with { Skill = jev.Skill with { Hint = jev.Skill.Hint with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.skill.hint.enabled", "turn a Jev decision point on", stderr, ignoredKeys);
        }

        if (jev.Hook?.AskBrake?.Enabled == true)
        {
            jev = jev with { Hook = jev.Hook with { AskBrake = jev.Hook.AskBrake with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.hook.askBrake.enabled", "turn a Jev decision point on", stderr, ignoredKeys);
        }

        if (jev.Claude?.Dialog?.Enabled == true)
        {
            jev = jev with { Claude = jev.Claude with { Dialog = jev.Claude.Dialog with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.claude.dialog.enabled", "turn a Jev decision point on", stderr, ignoredKeys);
        }

        if (jev.Input?.Escalate?.Enabled == true)
        {
            jev = jev with { Input = jev.Input with { Escalate = jev.Input.Escalate with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.input.escalate.enabled", "turn a Jev decision point on", stderr, ignoredKeys);
        }

        if (jev.Input?.Reply?.Enabled == true)
        {
            jev = jev with { Input = jev.Input with { Reply = jev.Input.Reply with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.input.reply.enabled", "turn a Jev decision point on", stderr, ignoredKeys);
        }

        return ReferenceEquals(jev, settings.Jev) ? settings : settings with { Jev = jev };
    }

    private static void WarnIgnoredJevKey(
        string filePath,
        string key,
        string action,
        TextWriter? stderr,
        ICollection<string>? ignoredKeys)
    {
        var file = DisplayText.Safe(filePath);
        WriteDisplayLine(stderr, $"warning: ignoring '{key}' in '{file}': only user settings can {action}");
        ignoredKeys?.Add(key);
    }

    /// <summary>
    ///     A project layer's <c>logging</c> section is removed, whatever its values, because only user settings choose where
    ///     the operator log goes and what it takes: one stderr warning per key set (<c>logging.file</c>, then
    ///     <c>logging.logLevel</c>), as for <see cref="WithProjectJevBraked" />, and each key added to
    ///     <paramref name="ignoredKeys" /> for its <c>settings-warning</c> record. The values are never shown.
    /// </summary>
    internal static Settings WithoutProjectLogging(Settings settings, string filePath, TextWriter? stderr, ICollection<string>? ignoredKeys)
    {
        if (settings.Logging is null)
        {
            return settings;
        }

        if (settings.Logging.File is not null)
        {
            WarnIgnoredJevKey(filePath, "logging.file", "set the log file", stderr, ignoredKeys);
        }

        if (settings.Logging.LogLevel is not null)
        {
            WarnIgnoredJevKey(filePath, "logging.logLevel", "set the operator log", stderr, ignoredKeys);
        }

        return settings with { Logging = null };
    }

    private static void WriteDisplayLine(TextWriter? stderr, string line)
    {
        try
        {
            (stderr ?? Console.Error).WriteLine(line);
        }
        catch
        {
            // Defensive: logging failures must never break non-fatal loading
        }
    }

    /// <summary>A loaded <c>.mcp.json</c>: its valid servers, and the names of the servers it skips for an unknown key.</summary>
    private sealed record NativeMcpFile(McpSettings Settings, HashSet<string> Skipped);

    /// <summary>
    ///     Loads native <c>.mcp.json</c>. Syntax and type errors are strict, as are server names in one
    ///     <c>mcpServers</c> object that differ only in letter case; a server definition with a key CodeNinja does
    ///     not understand (e.g. written for another tool) is skipped with a warning. Also returns the names of the servers
    ///     skipped for an unknown key (excluding names later redefined validly in the same document).
    /// </summary>
    private static NativeMcpFile LoadProjectMcpFileCore(string filePath, TextWriter? stderr, List<McpUnknownKey> unknownKeys)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(File.ReadAllText(filePath));
        }
        catch (JsonException ex)
        {
            throw new SettingsValidationException(filePath, "syntax", ex.Message);
        }

        using (document)
        {
            CheckValueKind(filePath, "root", document.RootElement, JsonValueKind.Object);
            var file = new NativeMcpFile(new McpSettings(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            foreach (var property in Properties(filePath, "root", document.RootElement))
            {
                if (property.Name != "mcpServers")
                {
                    var label = DisplayText.Safe(property.Name);

                    throw new SettingsValidationException(filePath, label, $"Unknown key '{label}'");
                }

                CheckValueKind(filePath, property.Name, property.Value, JsonValueKind.Object);
                file = ReadMcpServers(filePath, property.Value, stderr, unknownKeys);
            }

            return file;
        }
    }

    /// <summary>The servers of one <c>mcpServers</c> object, and the names it skips for an unknown key.</summary>
    private static NativeMcpFile ReadMcpServers(string filePath, JsonElement mcpServers, TextWriter? stderr, List<McpUnknownKey> unknownKeys)
    {
        var servers = new Dictionary<string, McpServerSettings>();
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Case-only name clashes are checked before any server is skipped, so a rejected file emits
        // no skip warnings or diagnostics records.
        var spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in Properties(filePath, "mcpServers", mcpServers))
        {
            if (OtherSpelling(spellings, server.Name) is { } other)
            {
                var name = DisplayText.Safe(server.Name);

                throw new SettingsValidationException(
                    filePath,
                    $"mcpServers.{name}",
                    $"Server name '{name}' differs only in letter case from '{DisplayText.Safe(other)}'");
            }
        }

        foreach (var server in Properties(filePath, "mcpServers", mcpServers))
        {
            var key = $"mcpServers.{DisplayText.Safe(server.Name)}";
            CheckValueKind(filePath, key, server.Value, JsonValueKind.Object);

            // Lazy: names after the first unknown key of a skipped server are never read.
            var unknown = Properties(filePath, key, server.Value).Select(p => p.Name)
                .FirstOrDefault(name => !_mcpServerKeys.Contains(name));

            if (unknown is not null)
            {
                string name = DisplayText.Safe(server.Name), field = DisplayText.Safe(unknown);
                var file = DisplayText.Safe(filePath);
                (stderr ?? Console.Error).WriteLine($"warning: MCP server '{name}' in '{file}' has unknown key '{field}'; continuing without it");

                unknownKeys.Add(new McpUnknownKey(name, field, file));
                servers.Remove(server.Name);
                skipped.Add(server.Name);

                continue;
            }

            servers[server.Name] = ReadMcpServer(filePath, key, server.Value);
            skipped.Remove(server.Name);
        }

        return new NativeMcpFile(new McpSettings(servers), skipped);
    }

    /// <summary>One validated server definition of a <c>.mcp.json</c>; <paramref name="key" /> is its error path.</summary>
    private static McpServerSettings ReadMcpServer(string filePath, string key, JsonElement server)
    {
        ValidateObject(filePath, key, server, _mcpServerRules, safeNames: true);
        try
        {
            return server.Deserialize(SettingsJsonContext.Read.McpServerSettings)!;
        }
        catch (JsonException ex)
        {
            throw new SettingsValidationException(filePath, key, ex.Message);
        }
    }

    /// <summary>
    ///     Records the spelling of <paramref name="name" /> in <paramref name="spellings" /> (keyed ignoring case) and returns
    ///     the earlier spelling when the name was already seen spelled differently; otherwise null.
    /// </summary>
    private static string? OtherSpelling(Dictionary<string, string> spellings, string name)
    {
        return !spellings.TryAdd(name, name) && spellings[name] != name ? spellings[name] : null;
    }

    /// <summary>
    ///     Removes servers whose names match <paramref name="names" /> case-insensitively, the same rule the
    ///     merged server map uses. Does not rely on the lower map's comparer, which may be ordinal.
    /// </summary>
    private static McpSettings? RemoveMcpServers(McpSettings? mcp, IReadOnlyCollection<string> names)
    {
        if (mcp?.Servers is null || names.Count == 0)
        {
            return mcp;
        }

        var remove = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

        if (!mcp.Servers.Keys.Any(remove.Contains))
        {
            return mcp;
        }

        var servers = new Dictionary<string, McpServerSettings>(mcp.Servers.Comparer);
        foreach (var (name, server) in mcp.Servers)
        {
            if (!remove.Contains(name))
            {
                servers[name] = server;
            }
        }

        return mcp with { Servers = servers };
    }

    /// <summary>
    ///     Resolves the user XDG configuration path. An XDG config home, from the override or from <c>XDG_CONFIG_HOME</c>,
    ///     is used only when it is nonblank and fully qualified; a relative one is ignored like an unset one, and the path
    ///     falls back to <c>~/.config</c>. A nonblank override stands in for the environment variable, and so does a
    ///     <paramref name="userHomeOverride" />.
    /// </summary>
    public static string ResolveUserConfigPath(string? xdgConfigHomeOverride = null, string? userHomeOverride = null)
    {
        var xdgConfigHome = XdgConfigHome(xdgConfigHomeOverride, userHomeOverride);

        if (string.IsNullOrWhiteSpace(xdgConfigHome) || !Path.IsPathFullyQualified(xdgConfigHome))
        {
            var home = userHomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            xdgConfigHome = Path.Combine(home, ".config");
        }

        return SettingsPath(Path.Combine(xdgConfigHome, "codeninja"));
    }

    internal static string ResolveProjectConfigPath(string projectRoot, bool local = false)
    {
        return SettingsPath(Path.Combine(projectRoot, ".codeninja"), local);
    }

    // One file per layer. Prefer an explicit JSONC file over a previously seeded JSON file; create JSON by default.
    private static string SettingsPath(string directory, bool local = false)
    {
        var name = local ? "settings.local" : "settings";
        var jsonc = Path.Combine(directory, name + ".jsonc");
        return File.Exists(jsonc) ? jsonc : Path.Combine(directory, name + ".json");
    }

    /// <summary>
    ///     The XDG config home to try: a nonblank override, else <c>XDG_CONFIG_HOME</c> unless a nonblank
    ///     <paramref name="userHomeOverride" /> stands in for the environment; otherwise null.
    /// </summary>
    private static string? XdgConfigHome(string? xdgConfigHomeOverride, string? userHomeOverride)
    {
        if (!string.IsNullOrWhiteSpace(xdgConfigHomeOverride))
        {
            return xdgConfigHomeOverride;
        }

        return string.IsNullOrWhiteSpace(userHomeOverride) ? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") : null;
    }

    /// <summary>
    ///     Loads a settings file and strictly validates that it contains no unknown keys or invalid value types.
    /// </summary>
    public static Settings LoadAndValidateSettingsFile(string filePath)
    {
        return ReadSettingsFile(filePath, keepRaw: false).Settings;
    }

    /// <summary>
    ///     Reads a settings file once and validates it as <see cref="LoadAndValidateSettingsFile" /> does, keeping the text
    ///     and the root element that were validated, so a change can apply to exactly that text.
    /// </summary>
    /// <exception cref="SettingsValidationException">The file is not valid settings.</exception>
    public static SettingsFile LoadSettingsFile(string filePath)
    {
        return ReadSettingsFile(filePath, keepRaw: true);
    }

    private static SettingsFile ReadSettingsFile(string filePath, bool keepRaw)
    {
        return ParseSettingsText(filePath, File.ReadAllText(filePath), keepRaw);
    }

    /// <summary>
    ///     Validates and reads settings text as <see cref="LoadAndValidateSettingsFile" /> does a file's;
    ///     <paramref name="label" /> names the text in errors as a file path does.
    /// </summary>
    /// <exception cref="SettingsValidationException">The text is not valid settings.</exception>
    internal static Settings ParseSettingsText(string label, string jsonText)
    {
        return ParseSettingsText(label, jsonText, keepRaw: false).Settings;
    }

    private static SettingsFile ParseSettingsText(string filePath, string jsonText, bool keepRaw)
    {
        // One UTF-8 copy serves both the validating parse and the deserializer, so the deserializer's error positions
        // stay those of the whole text.
        var utf8 = Encoding.UTF8.GetBytes(jsonText);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8, SettingsJsonContext.DocumentOptions);
        }
        catch (JsonException ex)
        {
            throw new SettingsValidationException(filePath, "syntax", ex.Message);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new SettingsValidationException(filePath, "root", "Root must be a JSON object");
            }

            ValidateObject(filePath, null, document.RootElement, _rootRules);

            Settings settings;
            try
            {
                settings = JsonSerializer.Deserialize(utf8, SettingsJsonContext.Read.Settings) ?? new Settings();
            }
            catch (JsonException ex)
            {
                var key = ex.Path ?? "unknown";

                throw new SettingsValidationException(filePath, key, ex.Message);
            }

            return new SettingsFile(
                WithUnsetKeysNormalized(settings, document.RootElement),
                jsonText,
                keepRaw ? document.RootElement.Clone() : default);
        }
    }

    /// <summary>
    ///     Record defaults would make a file that sets one key of a section override the section's other keys with their
    ///     defaults. Keys the file does not set become null, so lower layers (ultimately the built-in defaults) win. Jev point
    ///     groups and decision points deserialize to null when absent; their inner keys are merged by presence in
    ///     <c>MergeJev</c>.
    /// </summary>
    private static Settings WithUnsetKeysNormalized(Settings settings, JsonElement root)
    {
        if (settings.Hooks is { } hooks && PresentKeys(root, "hooks") is { } hookKeys)
        {
            settings = settings with { Hooks = OnlySetKeys(hooks, hookKeys) };
        }

        if (settings.Claude is { } claude && PresentKeys(root, "claude") is { } claudeKeys)
        {
            settings = settings with { Claude = OnlySetKeys(claude, claudeKeys) };
        }

        if (settings.Jev is { } jev && PresentKeys(root, "jev") is { } jevKeys)
        {
            settings = settings with { Jev = OnlySetKeys(jev, jevKeys) };
        }

        if (settings.Search is { } search && PresentKeys(root, "search", lastOnly: true) is { } searchKeys)
        {
            settings = settings with { Search = OnlySetKeys(search, searchKeys) };
        }

        if (settings.CodeIntel is { } codeIntel && PresentKeys(root, "codeIntel", lastOnly: true) is { } codeIntelKeys)
        {
            settings = settings with { CodeIntel = OnlySetKeys(codeIntel, codeIntelKeys) };
        }

        return settings;
    }

    /// <summary><paramref name="hooks" /> with its record-defaulted keys null unless <paramref name="set" /> names them.</summary>
    private static HookSettings OnlySetKeys(HookSettings hooks, HashSet<string> set)
    {
        return hooks with
        {
            AskDefault = set.Contains("askDefault") ? hooks.AskDefault : null,
            MaxStopContinuations = set.Contains("maxStopContinuations") ? hooks.MaxStopContinuations : null
        };
    }

    /// <summary><paramref name="claude" /> with its keys null unless <paramref name="set" /> names them.</summary>
    private static ClaudeSettings OnlySetKeys(ClaudeSettings claude, HashSet<string> set)
    {
        return new ClaudeSettings(
            set.Contains("hooks") ? claude.Hooks : null,
            set.Contains("skills") ? claude.Skills : null,
            set.Contains("agents") ? claude.Agents : null);
    }

    /// <summary><paramref name="jev" /> with its record-defaulted keys null unless <paramref name="set" /> names them.</summary>
    private static JevSettings OnlySetKeys(JevSettings jev, HashSet<string> set)
    {
        return jev with
        {
            Timeout = set.Contains("timeout") ? jev.Timeout : null,
            Preview = set.Contains("preview") ? jev.Preview : null,
            Model = set.Contains("model") ? jev.Model : null,
            ApiKey = set.Contains("apiKey") ? jev.ApiKey : null
        };
    }

    /// <summary><paramref name="search" /> with <c>respectIgnore</c> null unless <paramref name="set" /> names it.</summary>
    private static SearchSettings OnlySetKeys(SearchSettings search, HashSet<string> set)
    {
        return search with { RespectIgnore = set.Contains("respectIgnore") ? search.RespectIgnore : null };
    }

    /// <summary><paramref name="codeIntel" /> with <c>repoMapTokens</c> null unless <paramref name="set" /> names it.</summary>
    private static CodeIntelSettings OnlySetKeys(CodeIntelSettings codeIntel, HashSet<string> set)
    {
        return new CodeIntelSettings(set.Contains("repoMapTokens") ? codeIntel.RepoMapTokens : null);
    }

    /// <summary>
    ///     The key names, ignoring case, that <paramref name="root" /> sets in its <paramref name="section" /> object (the
    ///     section name matched ignoring case too); null when the file has no such object. When the name appears more than
    ///     once, the names of every such object count, or with <paramref name="lastOnly" /> those of the last one.
    /// </summary>
    private static HashSet<string>? PresentKeys(JsonElement root, string section, bool lastOnly = false)
    {
        HashSet<string>? present = null;
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, section, StringComparison.OrdinalIgnoreCase) ||
                property.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (present is null || lastOnly)
            {
                present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            present.UnionWith(property.Value.EnumerateObject().Select(key => key.Name));
        }

        return present;
    }

    // ----- Validation -----
    //
    // Each object is checked against a rule table: a key's rule is found by its name in lowercase (invariant), its error
    // path is "<parent>.<name>" (the name as written; MCP names as DisplayText.Safe shows them), and any other name fails as
    // "Unknown key '<name>'". Root sections use their canonical spelling as the parent, nested objects the path as written.
    // Tables are declared leaf first, since a static field is initialized in textual order.

    /// <summary>Checks the value of one key; <c>key</c> is its path as error messages show it.</summary>
    private delegate void Rule(string filePath, string key, JsonElement value);

    private static readonly Rule _stringValue = (f, k, v) => CheckValueKind(f, k, v, JsonValueKind.String);
    private static readonly Rule _numberValue = (f, k, v) => CheckValueKind(f, k, v, JsonValueKind.Number);
    private static readonly Rule _booleanValue = CheckBooleanValue;
    private static readonly Rule _stringArray = CheckStringArray;

    private static readonly Rule _nonEmptyStrings = (f, k, v) =>
    {
        if (v.ValueKind != JsonValueKind.Array ||
            v.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(ReadString(f, k, item))))
        {
            throw new SettingsValidationException(f, k, $"Expected an array of non-empty strings for key '{k}'");
        }
    };

    private static readonly FrozenDictionary<string, Rule> _shellToolRules = Rules(new()
    {
        { "timeout", PositiveInt(" (seconds)") },
        { "readonlyprefixes", _nonEmptyStrings }
    });

    private static readonly FrozenDictionary<string, Rule> _readToolRules = Rules(new()
    {
        { "maxfullchars", PositiveInt("") }
    });

    private static readonly FrozenDictionary<string, Rule> _toolsRules = Rules(new()
    {
        { "maxresultchars", PositiveInt("") },
        { "maxiterations", _numberValue },
        {
            "maxrepairs", (f, k, v) =>
            {
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var maxRepairs) || maxRepairs < 0)
                {
                    throw new SettingsValidationException(f, k, $"Expected a non-negative integer for key '{k}'");
                }
            }
        },
        { "timeoutseconds", _numberValue },
        { "bash", Object(_shellToolRules) },
        { "powershell", Object(_shellToolRules) },
        { "read", Object(_readToolRules) },
        {
            "shell", (f, k, v) =>
            {
                if (v.ValueKind != JsonValueKind.String || ReadString(f, k, v) is not (Shells.Bash or Shells.PowerShell))
                {
                    throw new SettingsValidationException(f, k, $"Expected '{Shells.Bash}' or '{Shells.PowerShell}' for key '{k}'");
                }
            }
        }
    });

    private static readonly FrozenDictionary<string, Rule> _searchRules = Rules(new()
    {
        { "respectignore", _booleanValue },
        {
            "sensitivefiles", (f, k, v) =>
            {
                _nonEmptyStrings(f, k, v);

                if (v.EnumerateArray().Any(item => item.GetString()!.StartsWith('!')))
                {
                    throw new SettingsValidationException(f, k, $"A pattern in '{k}' starts with '!'; patterns can only be added, never removed");
                }
            }
        }
    });

    private static readonly FrozenDictionary<string, Rule> _claudeRules = Rules(new()
    {
        { "hooks", _booleanValue },
        { "skills", _booleanValue },
        { "agents", _booleanValue }
    });

    private static readonly FrozenDictionary<string, Rule> _tmuxRules = Rules(new() { { "enabled", _booleanValue }, { "statuspane", _booleanValue } });

    private static readonly FrozenDictionary<string, Rule> _herdrRules = Rules(new() { { "enabled", _booleanValue } });

    private static readonly FrozenDictionary<string, Rule> _chatRules = Rules(new()
    {
        { "maxmessagechars", PositiveInt("") },
        { "maxmessages", PositiveInt("") },
        { "maxdeliverymessages", PositiveInt("") },
        { "maxwakeruns", IntRange(0, 1000) }
    });

    private static readonly FrozenDictionary<string, Rule> _contextRules = Rules(new()
    {
        { "warnpercent", IntRange(1, 100) },
        { "handoffpercent", IntRange(1, 100) },
        { "maxhandoffs", IntRange(0, 100) }
    });

    private static readonly FrozenDictionary<string, Rule> _handoffRules = Rules(new() { { "testcommands", _nonEmptyStrings } });

    private static readonly FrozenDictionary<string, Rule> _editorRules = Rules(new()
    {
        {
            "variable", (f, k, v) =>
            {
                if (v.ValueKind != JsonValueKind.String || ReadString(f, k, v) is not (EditorSettings.Editor or EditorSettings.Visual))
                {
                    throw new SettingsValidationException(f, k, $"Expected '{EditorSettings.Editor}' or '{EditorSettings.Visual}' for key '{k}'");
                }
            }
        }
    });

    /// <summary>
    ///     <c>agents.runners</c>: an object whose values are each one of <see cref="AgentsSettings.RunnerValues" />, matched
    ///     exactly; an entry's key is <c>agents.runners.&lt;name&gt;</c>. Names are not checked here, since agent types are
    ///     discovered later.
    /// </summary>
    /// <summary>
    ///     <c>agents.routing</c>: <c>policy</c>, one of <see cref="RoutingSettings.Policies" /> matched exactly, and
    ///     <c>deniedProviders</c>, provider names. A denied name need not be a known provider, since a custom one is any name.
    /// </summary>
    private static readonly FrozenDictionary<string, Rule> _routingRules = Rules(new()
    {
        {
            "policy", (f, k, v) =>
            {
                if (v.ValueKind != JsonValueKind.String || !RoutingSettings.Policies.Contains(ReadString(f, k, v)))
                {
                    throw new SettingsValidationException(f, k, $"Expected {QuotedChoices(RoutingSettings.Policies)} for key '{k}'");
                }
            }
        },
        { "deniedproviders", _nonEmptyStrings }
    });

    /// <summary>
    ///     <c>agents.claude</c>: <c>interactive</c>, a boolean, and <c>idleMinutes</c>, a positive integer.
    /// </summary>
    private static readonly FrozenDictionary<string, Rule> _claudeRunnerRules = Rules(new()
    {
        { "interactive", _booleanValue },
        { "idleminutes", PositiveInt("") }
    });

    /// <summary>
    ///     <c>agents.questions</c>: <c>timeoutMinutes</c>, a positive integer, and <c>maxPerWindow</c>, an integer from 0 to 1000.
    /// </summary>
    private static readonly FrozenDictionary<string, Rule> _questionRules = Rules(new()
    {
        { "timeoutminutes", PositiveInt("") },
        { "maxperwindow", IntRange(0, 1000) }
    });

    private static readonly FrozenDictionary<string, Rule> _agentsRules = Rules(new()
    {
        { "routing", Object(_routingRules) },
        { "claude", Object(_claudeRunnerRules) },
        { "questions", Object(_questionRules) },
        {
            "runners", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.Object);
                foreach (var entry in Properties(f, k, v))
                {
                    var entryKey = $"{k}.{entry.Name}";
                    if (entry.Value.ValueKind != JsonValueKind.String ||
                        !AgentsSettings.RunnerValues.Contains(ReadString(f, entryKey, entry.Value)))
                    {
                        throw new SettingsValidationException(
                            f,
                            entryKey,
                            $"Expected {QuotedChoices(AgentsSettings.RunnerValues)} for key '{entryKey}'");
                    }
                }
            }
        }
    });

    private static readonly FrozenDictionary<string, Rule> _codeIntelRules = Rules(new() { { "repomaptokens", _numberValue } });

    private static readonly FrozenDictionary<string, Rule> _jevPointRules = Rules(new()
    {
        {
            "threshold", (f, k, v) =>
            {
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var threshold) ||
                    double.IsNaN(threshold) || threshold < 0 || threshold > 1)
                {
                    throw new SettingsValidationException(f, k, $"Expected a number in [0, 1] for key '{k}'");
                }
            }
        },
        { "enabled", _booleanValue }
    });

    private static readonly Rule _jevPoint = Object(_jevPointRules);

    private static readonly FrozenDictionary<string, Rule> _jevRules = Rules(new()
    {
        { "timeout", PositiveInt(" (seconds)") },
        { "enabled", _booleanValue },
        { "preview", _booleanValue },
        { "model", _stringValue },
        { "apikey", _stringValue },
        { "search", JevGroup("rerank") },
        { "subagent", JevGroup("route") },
        { "skill", JevGroup("hint") },
        { "hook", JevGroup("askBrake") },
        { "claude", JevGroup("dialog") },
        { "input", JevGroup("escalate", "reply") }
    });

    private static readonly FrozenDictionary<string, Rule> _mcpToolsRules = Rules(new()
    {
        { "allow", _stringArray },
        { "deny", _stringArray }
    });

    private static readonly Rule _mcpNamedStrings = (f, k, v) =>
    {
        CheckValueKind(f, k, v, JsonValueKind.Object);
        foreach (var entry in Properties(f, k, v))
        {
            CheckValueKind(f, $"{k}.{DisplayText.Safe(entry.Name)}", entry.Value, JsonValueKind.String);
        }
    };

    private static readonly FrozenDictionary<string, Rule> _mcpServerRules = Rules(new()
    {
        { "command", _stringValue },
        { "url", _stringValue },
        { "type", _stringValue },
        { "access", _stringValue },
        { "args", _stringArray },
        { "env", _mcpNamedStrings },
        { "headers", _mcpNamedStrings },
        { "readonlyhint", _booleanValue },
        { "tools", Object(_mcpToolsRules, safeNames: true) }
    });

    private static readonly Rule _mcpServer = Object(_mcpServerRules, safeNames: true);

    private static readonly FrozenDictionary<string, Rule> _mcpRules = Rules(new()
    {
        {
            "connecttimeout", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.Number);

                if (!v.TryGetInt32(out var timeout) || timeout <= 0)
                {
                    throw new SettingsValidationException(f, k, "Must be a positive integer number of seconds");
                }
            }
        },
        {
            "servers", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.Object);

                // Case-only name clashes within one servers object are rejected (as for .mcp.json): they would
                // otherwise survive as two servers or collapse into one depending on whether a lower layer has mcp.
                var spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var server in Properties(f, k, v))
                {
                    if (OtherSpelling(spellings, server.Name) is { } other)
                    {
                        var name = DisplayText.Safe(server.Name);

                        throw new SettingsValidationException(
                            f,
                            $"{k}.{name}",
                            $"Server name '{name}' differs only in letter case from '{DisplayText.Safe(other)}'");
                    }

                    _mcpServer(f, $"{k}.{DisplayText.Safe(server.Name)}", server.Value);
                }
            }
        }
    });

    private static readonly FrozenDictionary<string, Rule> _lspServerRules = Rules(new()
    {
        {
            "command", (f, k, v) =>
            {
                if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(ReadString(f, k, v)))
                {
                    throw new SettingsValidationException(f, k, $"Expected a non-empty string for key '{k}'");
                }
            }
        },
        { "args", _stringArray }
    });

    private static readonly Rule _lspServer = Object(_lspServerRules);

    private static readonly FrozenDictionary<string, Rule> _lspRules = Rules(new()
    {
        { "timeout", PositiveInt(" (seconds)") },
        { "servers", CheckLspServers }
    });

    private static readonly FrozenDictionary<string, Rule> _hookCommandRules = Rules(new()
    {
        { "type", _stringValue },
        { "command", _stringValue },
        { "timeout", _numberValue }
    });

    private static readonly FrozenDictionary<string, Rule> _hookMatcherRules = Rules(new()
    {
        { "matcher", _stringValue },
        { "hooks", Entries(_hookCommandRules) }
    });

    private static readonly Rule _hookEvent = Entries(_hookMatcherRules);

    private static readonly FrozenDictionary<string, Rule> _hooksRules = Rules(new()
    {
        {
            "askdefault", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.String);
                var askDefault = ReadString(f, k, v);

                if (!string.Equals(askDefault, "allow", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(askDefault, "deny", StringComparison.OrdinalIgnoreCase))
                {
                    throw new SettingsValidationException(f, k, $"'{askDefault}' is not supported; askDefault must be 'allow' or 'deny'");
                }
            }
        },
        {
            "maxstopcontinuations", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.Number);

                if (!v.TryGetInt32(out var maxStop) || maxStop < 0)
                {
                    throw new SettingsValidationException(f, k, $"Expected a non-negative integer for key '{k}'");
                }
            }
        },
        { "sessionstart", _hookEvent },
        { "userpromptsubmit", _hookEvent },
        { "pretooluse", _hookEvent },
        { "posttooluse", _hookEvent },
        { "stop", _hookEvent },
        { "subagentstop", _hookEvent }
    });

    private static readonly FrozenDictionary<string, Rule> _samplingRules = Rules(new()
    {
        { "temperature", _numberValue },
        { "topp", _numberValue },
        { "topk", _numberValue }
    });

    /// <summary>
    ///     The keys of one <c>profiles</c> element. The keys of the old object form fail with a hint: <c>modelId</c>,
    ///     <c>reasoningEffort</c> and an object <c>provider</c>, and so do <c>endpoint</c>, <c>apiKey</c> and <c>protocol</c>,
    ///     which belong to the provider definition now. The rules that span keys are <see cref="CheckProfileElement" />'s.
    /// </summary>
    private static readonly FrozenDictionary<string, Rule> _profileRules = Rules(new()
    {
        { "name", _stringValue },
        { "type", OneOf(Profile.Types) },
        {
            "provider", (f, k, v) =>
            {
                if (v.ValueKind == JsonValueKind.Object)
                {
                    throw new SettingsValidationException(
                        f,
                        k,
                        "'provider' is now the name of a provider definition, such as 'fireworks'; define its 'endpoint', " +
                        "'apiKey' and 'auth' under providers.<name>");
                }

                CheckValueKind(f, k, v, JsonValueKind.String);
            }
        },
        { "model", _stringValue },
        {
            "effort", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.String);
                var levels = ReadString(f, k, v)!.Split('|', StringSplitOptions.TrimEntries);
                if (levels.Contains("default", StringComparer.OrdinalIgnoreCase))
                {
                    throw new SettingsValidationException(f, k, "'default' is reserved for /effort default; remove that option or omit the profile's effort key");
                }

                if (levels.Any(string.IsNullOrEmpty) || levels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != levels.Length)
                {
                    throw new SettingsValidationException(f, k, $"Expected distinct non-blank effort options separated by '|' for key '{k}'");
                }
            }
        },
        { "cost", OneOf(Profile.CostClasses) },
        { "description", _stringValue },
        { "endpoint", NoLongerAProfileKey("endpoint") },
        { "apikey", NoLongerAProfileKey("apiKey") },
        { "protocol", NoLongerAProfileKey("protocol") },
        { "sampling", Object(_samplingRules) },
        { "promptvariant", _stringValue },
        {
            "editformat", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.String);
                var editFormat = ReadString(f, k, v);

                if (editFormat != EditFormats.SearchReplace)
                {
                    throw new SettingsValidationException(f, k, $"'{editFormat}' is not supported; editFormat must be '{EditFormats.SearchReplace}'");
                }
            }
        },
        {
            "extras", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.Object);
                CheckExtrasText(f, k, v);
            }
        },
        { "contextwindow", PositiveInt(" (tokens)") },
        { "looplimit", PositiveInt("") },
        { "modelid", Renamed("modelId", "model") },
        { "reasoningeffort", Renamed("reasoningEffort", "effort") }
    });

    /// <summary>
    ///     The keys of a profile that configure the API request, which a harness profile never makes: it may set only its
    ///     name, type, provider, model, effort, cost and description. In lowercase, as the rule tables are keyed.
    /// </summary>
    private static readonly FrozenSet<string> _requestKeys = new[]
    {
        "sampling", "promptvariant", "editformat", "extras", "contextwindow", "looplimit"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    ///     The keys of one provider definition (<see cref="ProviderDefinition" />), at <c>providers.&lt;name&gt;</c>. The rules
    ///     that span keys are <see cref="CheckProviderDefinition" />'s.
    /// </summary>
    private static readonly FrozenDictionary<string, Rule> _providerRules = Rules(new()
    {
        { "endpoint", _stringValue },
        { "apikey", _stringValue },
        {
            "protocol", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.String);
                var protocol = ReadString(f, k, v);

                // Blank means chat-completions (ProtocolClientSupport.ProtocolOf), or responses with the ChatGPT sign-in; any
                // other value is one of the list as written, apart from case.
                if (!string.IsNullOrWhiteSpace(protocol) && !Profile.Protocols.Contains(protocol, StringComparer.OrdinalIgnoreCase))
                {
                    throw new SettingsValidationException(f, k, $"'{protocol}' is not supported; protocol must be {QuotedChoices(Profile.Protocols)}");
                }
            }
        },
        { "auth", OneOf([ProviderDefinition.ChatGptAuth]) }
    });

    /// <summary>
    ///     <c>logging.logLevel</c>: an object whose values are each one of <see cref="LoggingSettings.Levels" />, matched
    ///     ignoring case; an entry's key is <c>logging.logLevel.&lt;category&gt;</c>. Any name is a category prefix, with at
    ///     most one <c>*</c> wildcard (.NET's filter rules reject more).
    /// </summary>
    private static readonly FrozenDictionary<string, Rule> _loggingRules = Rules(new()
    {
        {
            "loglevel", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.Object);
                foreach (var entry in Properties(f, k, v))
                {
                    var entryKey = $"{k}.{DisplayText.Safe(entry.Name)}";
                    if (entry.Name.Count(c => c == '*') > 1)
                    {
                        throw new SettingsValidationException(f, entryKey, $"A category in '{k}' has more than one '*'");
                    }

                    if (entry.Value.ValueKind != JsonValueKind.String || !LoggingSettings.TryParseLevel(ReadString(f, entryKey, entry.Value), out _))
                    {
                        throw new SettingsValidationException(f, entryKey, $"Expected {QuotedChoices(LoggingSettings.Levels)} for key '{entryKey}'");
                    }
                }
            }
        },
        { "file", _stringValue }
    });

    private static readonly FrozenDictionary<string, Rule> _rootRules = Rules(new()
    {
        { "defaultprofile", _stringValue },
        {
            "effort", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.String);
                var level = ReadString(f, k, v);
                if (string.IsNullOrWhiteSpace(level) || level.Contains('|'))
                {
                    throw new SettingsValidationException(f, k, $"Expected a single non-blank effort level for key '{k}'");
                }

                if (string.Equals(level.Trim(), "default", StringComparison.OrdinalIgnoreCase))
                {
                    throw new SettingsValidationException(f, k, "'default' is reserved for /effort default; omit the effort key or use /config effort --unset");
                }
            }
        },
        { "profiles", ValidateProfilesArray },
        { "providers", ValidateProvidersMap },
        { "tools", Section("tools", _toolsRules) },
        { "hooks", Section("hooks", _hooksRules) },
        { "jev", Section("jev", _jevRules) },
        { "mcp", Section("mcp", _mcpRules, safeNames: true) },
        { "codeintel", Section("codeIntel", _codeIntelRules) },
        { "search", Section("search", _searchRules) },
        { "claude", Section("claude", _claudeRules) },
        { "context", Section("context", _contextRules) },
        { "handoff", Section("handoff", _handoffRules) },
        { "agents", Section("agents", _agentsRules) },
        { "lsp", Section("lsp", _lspRules) },
        { "logging", Section("logging", _loggingRules) },
        { "editor", Section("editor", _editorRules) },
        { "tmux", Section("tmux", _tmuxRules) },
        { "chat", Section("chat", _chatRules) },
        { "herdr", Section("herdr", _herdrRules) }
    });

    /// <summary>
    ///     Checks every key of the object <paramref name="element" /> against <paramref name="rules" />, in document order;
    ///     a key without a rule is unknown. <paramref name="parentKey" /> is null for the root, whose keys are their own path.
    ///     <paramref name="safeNames" /> shows key names through <see cref="DisplayText.Safe" /> in paths and messages.
    /// </summary>
    private static void ValidateObject(
        string filePath,
        string? parentKey,
        JsonElement element,
        FrozenDictionary<string, Rule> rules,
        bool safeNames = false)
    {
        foreach (var property in Properties(filePath, parentKey ?? "root", element))
        {
            var label = safeNames ? DisplayText.Safe(property.Name) : property.Name;
            var key = parentKey is null ? label : $"{parentKey}.{label}";

            if (!rules.TryGetValue(property.Name.ToLowerInvariant(), out var rule))
            {
                throw new SettingsValidationException(filePath, key, $"Unknown key '{label}'");
            }

            rule(filePath, key, property.Value);
        }
    }

    /// <summary>A rule table; names are given in lowercase.</summary>
    private static FrozenDictionary<string, Rule> Rules(Dictionary<string, Rule> rules)
    {
        return rules.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>A root section: an object whose keys' paths start with its canonical <paramref name="name" />.</summary>
    private static Rule Section(string name, FrozenDictionary<string, Rule> rules, bool safeNames = false)
    {
        return (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Object);
            ValidateObject(f, name, v, rules, safeNames);
        };
    }

    /// <summary>A nested object, its keys' paths starting with its own path as written.</summary>
    private static Rule Object(FrozenDictionary<string, Rule> rules, bool safeNames = false)
    {
        return (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Object);
            ValidateObject(f, k, v, rules, safeNames);
        };
    }

    /// <summary>An array of objects, each checked against <paramref name="rules" /> at <c>&lt;key&gt;[&lt;index&gt;]</c>.</summary>
    private static Rule Entries(FrozenDictionary<string, Rule> rules)
    {
        return (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Array);
            var index = 0;
            foreach (var entry in v.EnumerateArray())
            {
                var entryKey = $"{k}[{index}]";
                CheckValueKind(f, entryKey, entry, JsonValueKind.Object);
                ValidateObject(f, entryKey, entry, rules);
                index++;
            }
        };
    }

    /// <summary>
    ///     A Jev point group (<c>jev.search</c>, ...): an object whose only keys are <paramref name="points" />, matched
    ///     ignoring case, each holding that point's settings.
    /// </summary>
    private static Rule JevGroup(params string[] points)
    {
        return (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Object);
            foreach (var property in Properties(f, k, v))
            {
                var key = $"{k}.{property.Name}";

                if (!points.Any(point => string.Equals(property.Name, point, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new SettingsValidationException(f, key, $"Unknown key '{property.Name}'");
                }

                _jevPoint(f, key, property.Value);
            }
        };
    }

    /// <summary>A positive 32-bit integer; <paramref name="unit" /> (such as <c> (seconds)</c>) names its unit in the message.</summary>
    private static Rule PositiveInt(string unit)
    {
        return (f, k, v) =>
        {
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var value) || value <= 0)
            {
                throw new SettingsValidationException(f, k, $"Expected a positive integer{unit} for key '{k}'");
            }
        };
    }

    /// <summary>A 32-bit integer from <paramref name="min" /> to <paramref name="max" />.</summary>
    private static Rule IntRange(int min, int max)
    {
        return (f, k, v) =>
        {
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var value) || value < min || value > max)
            {
                throw new SettingsValidationException(f, k, $"Expected an integer from {min} to {max} for key '{k}'");
            }
        };
    }

    private static void CheckStringArray(string filePath, string key, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array ||
            value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
        {
            throw new SettingsValidationException(filePath, key, $"Expected an array of strings for key '{key}'");
        }
    }

    /// <summary>
    ///     <c>lsp.servers</c>: an object keyed by one of <see cref="LspSettings.ServerIds" />, matched ignoring case, each
    ///     entry a complete server definition with a <c>command</c>.
    /// </summary>
    private static void CheckLspServers(string filePath, string key, JsonElement value)
    {
        CheckValueKind(filePath, key, value, JsonValueKind.Object);

        // Case-only id clashes within one servers object are rejected, as for mcp.servers.
        var spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in Properties(filePath, key, value))
        {
            var name = DisplayText.Safe(server.Name);
            var serverKey = $"{key}.{name}";

            if (!LspSettings.ServerIds.Contains(server.Name, StringComparer.OrdinalIgnoreCase))
            {
                throw new SettingsValidationException(
                    filePath,
                    serverKey,
                    $"Unknown language server '{name}'; expected {QuotedChoices(LspSettings.ServerIds)}");
            }

            if (OtherSpelling(spellings, server.Name) is { } other)
            {
                throw new SettingsValidationException(
                    filePath,
                    serverKey,
                    $"Server id '{name}' differs only in letter case from '{DisplayText.Safe(other)}'");
            }

            _lspServer(filePath, serverKey, server.Value);

            if (!server.Value.EnumerateObject().Any(p => string.Equals(p.Name, "command", StringComparison.OrdinalIgnoreCase)))
            {
                throw new SettingsValidationException(filePath, $"{serverKey}.command", $"Missing required key '{serverKey}.command'");
            }
        }
    }

    /// <summary>
    ///     <c>profiles</c>: an array of profile objects (<see cref="Profile" />), each checked at <c>profiles[&lt;i&gt;]</c>
    ///     against <see cref="_profileRules" />, then <see cref="CheckProfileElement" />. Names are unique ignoring case within
    ///     one file; across files a same-named profile is an override. The old object form fails with a pointer to the README.
    /// </summary>
    private static void ValidateProfilesArray(string filePath, string key, JsonElement profiles)
    {
        if (profiles.ValueKind == JsonValueKind.Object)
        {
            throw new SettingsValidationException(
                filePath,
                key,
                "profiles are now an array of objects, each with a 'name' (see 'Model profiles' in README.md; " +
                "'codeninja profiles defaults' prints the shipped ones)");
        }

        CheckValueKind(filePath, key, profiles, JsonValueKind.Array);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var element in profiles.EnumerateArray())
        {
            var elementKey = $"{key}[{index}]";
            CheckValueKind(filePath, elementKey, element, JsonValueKind.Object);
            ValidateObject(filePath, elementKey, element, _profileRules);
            var name = CheckProfileElement(filePath, elementKey, element);

            if (!names.TryAdd(name, elementKey))
            {
                throw new SettingsValidationException(
                    filePath,
                    $"{elementKey}.name",
                    $"Profile name '{DisplayText.Safe(name)}' is already used by {names[name]} (names are unique ignoring case)");
            }

            index++;
        }
    }

    /// <summary>
    ///     The rules of one profile element that span its keys, checked once each key is valid; like the deserializer, the
    ///     last of several same-named keys (ignoring case) is the one that counts. <c>name</c>, <c>type</c> and
    ///     <c>provider</c> are required and non-blank, and so is <c>model</c> unless the provider is a harness. Whether a
    ///     non-harness provider is defined is checked once the layers are merged (<see cref="CheckProfileProviders" />). A
    ///     harness profile is <c>sub</c>, sets none of <see cref="_requestKeys" />, has no blank <c>model</c> or <c>effort</c>,
    ///     and for opencode has a <c>model</c> when it has an <c>effort</c>.
    /// </summary>
    /// <returns>The profile's name.</returns>
    private static string CheckProfileElement(string filePath, string key, JsonElement element)
    {
        var fields = new Dictionary<string, JsonProperty>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            fields[property.Name.ToLowerInvariant()] = property;
        }

        string Required(string name)
        {
            if (!fields.TryGetValue(name.ToLowerInvariant(), out var field))
            {
                throw new SettingsValidationException(filePath, $"{key}.{name}", $"Missing required key '{key}.{name}'");
            }

            var text = ReadString(filePath, $"{key}.{field.Name}", field.Value);
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new SettingsValidationException(filePath, $"{key}.{field.Name}", $"Expected a non-blank string for key '{key}.{field.Name}'");
            }

            return text;
        }

        void NonBlankIfSet(string name)
        {
            if (fields.ContainsKey(name.ToLowerInvariant()))
            {
                Required(name);
            }
        }

        var profileName = Required("name");
        var type = Required("type");
        var provider = Required("provider");
        if (HarnessProviders.IsHarness(provider))
        {
            if (type != Profile.SubType)
            {
                throw new SettingsValidationException(
                    filePath,
                    $"{key}.{fields["type"].Name}",
                    $"provider '{provider}' is a harness, which runs only sub-agents; type must be '{Profile.SubType}'");
            }

            if (fields.Keys.FirstOrDefault(_requestKeys.Contains) is { } lowercaseKey)
            {
                var requestKey = fields[lowercaseKey].Name;
                throw new SettingsValidationException(
                    filePath,
                    $"{key}.{requestKey}",
                    $"'{requestKey}' is not allowed with provider '{provider}', a harness that uses its own settings");
            }

            // A harness passes its model and effort to its CLI as they are, so a blank one is refused here.
            NonBlankIfSet("model");
            NonBlankIfSet("effort");

            if (provider == HarnessProviders.Opencode && fields.ContainsKey("effort") && !fields.ContainsKey("model"))
            {
                throw new SettingsValidationException(
                    filePath,
                    $"{key}.model",
                    $"Missing required key '{key}.model': provider '{provider}' sends the effort as a variant of the model");
            }

            return profileName;
        }

        Required("model");

        return profileName;
    }

    /// <summary>
    ///     <c>providers</c>: a map of provider definitions (<see cref="ProviderDefinition" />) by name, matched exactly, each
    ///     checked at <c>providers.&lt;name&gt;</c> against <see cref="_providerRules" />, then
    ///     <see cref="CheckProviderDefinition" />. A harness name is refused, since the harnesses are built in, and the old
    ///     <c>providers.maxRepairs</c> number fails naming its new key.
    /// </summary>
    private static void ValidateProvidersMap(string filePath, string key, JsonElement providers)
    {
        CheckValueKind(filePath, key, providers, JsonValueKind.Object);
        foreach (var entry in Properties(filePath, key, providers))
        {
            var name = DisplayText.Safe(entry.Name);
            var entryKey = $"{key}.{name}";
            if (string.Equals(entry.Name, "maxRepairs", StringComparison.OrdinalIgnoreCase) && entry.Value.ValueKind == JsonValueKind.Number)
            {
                throw new SettingsValidationException(filePath, entryKey, "'providers.maxRepairs' is now 'tools.maxRepairs'");
            }

            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                throw new SettingsValidationException(filePath, entryKey, "A provider name must not be blank");
            }

            if (HarnessProviders.IsHarness(entry.Name))
            {
                throw new SettingsValidationException(
                    filePath,
                    entryKey,
                    $"'{name}' is a harness provider, which is built in; define the provider under another name");
            }

            CheckValueKind(filePath, entryKey, entry.Value, JsonValueKind.Object);
            ValidateObject(filePath, entryKey, entry.Value, _providerRules);
            CheckProviderDefinition(filePath, entryKey, entry.Value);
        }
    }

    /// <summary>
    ///     The rules of one provider definition that span its keys, the last of several same-named keys (ignoring case)
    ///     counting: <c>auth: "chatgpt"</c> needs protocol <c>responses</c> (a blank or missing one means it) and replaces the
    ///     key, so it sets no <c>apiKey</c>; and a definition without a non-blank <c>endpoint</c> needs a client with a
    ///     default one, protocol <c>anthropic</c> or <c>auth: "chatgpt"</c>, since there is no implicit endpoint.
    /// </summary>
    private static void CheckProviderDefinition(string filePath, string key, JsonElement element)
    {
        var fields = new Dictionary<string, JsonProperty>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            fields[property.Name.ToLowerInvariant()] = property;
        }

        string? Text(string name)
        {
            return fields.TryGetValue(name, out var field) ? ReadString(filePath, $"{key}.{field.Name}", field.Value) : null;
        }

        var signsIn = Text("auth") == ProviderDefinition.ChatGptAuth;
        var protocol = Text("protocol");
        if (signsIn)
        {
            if (!string.IsNullOrWhiteSpace(protocol) && !string.Equals(protocol, Profile.ResponsesProtocol, StringComparison.OrdinalIgnoreCase))
            {
                throw new SettingsValidationException(
                    filePath,
                    $"{key}.{fields["protocol"].Name}",
                    $"auth '{ProviderDefinition.ChatGptAuth}' needs protocol '{Profile.ResponsesProtocol}'");
            }

            if (fields.TryGetValue("apikey", out var apiKey))
            {
                throw new SettingsValidationException(
                    filePath,
                    $"{key}.{apiKey.Name}",
                    $"auth '{ProviderDefinition.ChatGptAuth}' signs in with 'codeninja login chatgpt' instead of an API key; remove '{apiKey.Name}'");
            }
        }

        if (string.IsNullOrWhiteSpace(Text("endpoint")) && !signsIn &&
            !string.Equals(protocol, Profile.AnthropicProtocol, StringComparison.OrdinalIgnoreCase))
        {
            throw new SettingsValidationException(
                filePath,
                $"{key}.endpoint",
                $"Missing required key '{key}.endpoint': only protocol '{Profile.AnthropicProtocol}' and auth " +
                $"'{ProviderDefinition.ChatGptAuth}' have a default endpoint");
        }
    }

    /// <summary>A profile key that moved to the provider definition: it fails, saying where it went.</summary>
    private static Rule NoLongerAProfileKey(string name)
    {
        return (f, k, _) => throw new SettingsValidationException(
            f,
            k,
            $"'{name}' is no longer a profile key; define the provider under providers.<name>");
    }

    /// <summary>A rule for an enumerated string: one of <paramref name="values" />, matched exactly.</summary>
    private static Rule OneOf(IReadOnlyList<string> values)
    {
        return (f, k, v) =>
        {
            if (v.ValueKind != JsonValueKind.String || !values.Contains(ReadString(f, k, v)))
            {
                throw new SettingsValidationException(f, k, $"Expected {QuotedChoices(values)} for key '{k}'");
            }
        };
    }

    /// <summary>A key of the old profile form: it fails, naming the key that replaced it.</summary>
    private static Rule Renamed(string oldName, string newName)
    {
        return (f, k, _) => throw new SettingsValidationException(f, k, $"'{oldName}' is now '{newName}'");
    }

    private static void CheckBooleanValue(string filePath, string key, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.True && value.ValueKind != JsonValueKind.False)
        {
            throw new SettingsValidationException(filePath, key, $"Expected boolean value for key '{key}'");
        }
    }

    private static void CheckValueKind(string filePath, string key, JsonElement value, JsonValueKind expectedKind)
    {
        if (value.ValueKind != expectedKind)
        {
            throw new SettingsValidationException(filePath, key, $"Expected {expectedKind} value for key '{key}', got {value.ValueKind}");
        }
    }

    /// <summary>
    ///     Enumerates the properties of <paramref name="element" />, an object, reading each name before yielding it. A
    ///     name with an unpaired UTF-16 surrogate escape cannot be read as a string, so it fails here, where the loop
    ///     first reads it, as a settings error naming <paramref name="key" />, the object's own validator key. Lazy like
    ///     <see cref="JsonElement.EnumerateObject" />: names after the point where the caller stops are never read.
    /// </summary>
    private static IEnumerable<JsonProperty> Properties(string filePath, string key, JsonElement element)
    {
        foreach (var property in element.EnumerateObject())
        {
            try
            {
                _ = property.Name;
            }
            catch (InvalidOperationException)
            {
                throw new SettingsValidationException(filePath, key, "A key name in this object contains an unpaired UTF-16 surrogate escape");
            }

            yield return property;
        }
    }

    /// <summary>
    ///     Reads <paramref name="value" />, already checked to be a JSON string. A value with an unpaired UTF-16
    ///     surrogate escape cannot be read as a string, so it fails as a settings error naming <paramref name="key" />.
    /// </summary>
    private static string? ReadString(string filePath, string key, JsonElement value)
    {
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            throw new SettingsValidationException(filePath, key, "Value contains an unpaired UTF-16 surrogate escape");
        }
    }

    /// <summary>The accepted values of an error message, quoted: <c>'a'</c>, <c>'a' or 'b'</c>, <c>'a', 'b' or 'c'</c>.</summary>
    private static string QuotedChoices(IReadOnlyList<string> values)
    {
        var quoted = values.Select(value => $"'{value}'").ToArray();

        return quoted.Length == 1 ? quoted[0] : $"{string.Join(", ", quoted[..^1])} or {quoted[^1]}";
    }

    /// <summary>
    ///     Reads every key name and string value of a profile's free-form <c>extras</c> at any depth, in document order,
    ///     so an unpaired UTF-16 surrogate escape there is a settings error at load rather than a failure at request time.
    ///     An object's names go through <see cref="Properties" /> (the error names that object's key) and each child's key
    ///     is <c>&lt;key&gt;.&lt;name&gt;</c>; an array item's key is <c>&lt;key&gt;[&lt;i&gt;]</c>; a string goes through
    ///     <see cref="ReadString" /> (the error names the string's own key). Numbers, booleans and null are not read.
    ///     Recursion depth is bounded by <see cref="JsonDocument" />'s maximum depth.
    /// </summary>
    private static void CheckExtrasText(string filePath, string key, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in Properties(filePath, key, element))
                {
                    CheckExtrasText(filePath, $"{key}.{property.Name}", property.Value);
                }

                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    CheckExtrasText(filePath, $"{key}[{index++}]", item);
                }

                break;
            case JsonValueKind.String:
                ReadString(filePath, key, element);

                break;
        }
    }

    /// <summary>
    ///     Merges high-precedence settings over low-precedence settings.
    ///     Objects merge key by key, lists replace, and a profile replaces as a whole by name, in its place (names match
    ///     case-insensitively, and the merged profile is the higher tier's); profiles new to the higher tier are appended.
    /// </summary>
    public static Settings MergeSettings(Settings lower, Settings higher)
    {
        // Section by section, in the record's order. defaultProfile: higher wins if non-null.
        return new Settings(
            higher.DefaultProfile ?? lower.DefaultProfile,

            // Profiles: a profile replaces as a whole by name, in place; new names are appended
            MergeProfiles(lower.Profiles, higher.Profiles),

            // Every other section is an object that merges key by key, a non-null higher value winning, except where noted.
            // Providers: a definition replaces the lower one of the same name whole, names matched exactly
            MergeDictionary(lower.Providers, higher.Providers, StringComparer.Ordinal),
            MergeObjects(lower.Tools, higher.Tools, (l, h) => new ToolSettings(
                Set(h.MaxResultChars) ?? l.MaxResultChars,
                Set(h.MaxIterations) ?? l.MaxIterations,
                Set(h.TimeoutSeconds) ?? l.TimeoutSeconds,
                MergeShellTool(l.Bash, h.Bash, (timeout, prefixes) => new BashToolSettings(timeout, prefixes)),
                h.Shell ?? l.Shell,
                MergeShellTool(l.PowerShell, h.PowerShell, (timeout, prefixes) => new PowerShellToolSettings(timeout, prefixes)),
                h.MaxRepairs ?? l.MaxRepairs,
                MergeObjects(l.Read, h.Read, (lr, hr) => new ReadToolSettings(hr.MaxFullChars ?? lr.MaxFullChars)))),

            // Hooks: lists concatenate in precedence order (higher first, then lower)
            MergeHooksInternal(lower.Hooks, higher.Hooks),
            MergeJev(lower.Jev, higher.Jev),
            MergeMcp(lower.Mcp, higher.Mcp),
            MergeObjects(lower.CodeIntel, higher.CodeIntel, (l, h) => new CodeIntelSettings(h.RepoMapTokens ?? l.RepoMapTokens)),
            MergeObjects(lower.Search, higher.Search, (l, h) => new SearchSettings(
                h.RespectIgnore ?? l.RespectIgnore,
                UnionPatterns(l.SensitiveFiles, h.SensitiveFiles))),
            MergeObjects(lower.Claude, higher.Claude, (l, h) => new ClaudeSettings(
                h.Hooks ?? l.Hooks,
                h.Skills ?? l.Skills,
                h.Agents ?? l.Agents)),
            MergeObjects(lower.Context, higher.Context, (l, h) => new ContextSettings(
                h.WarnPercent ?? l.WarnPercent,
                h.HandoffPercent ?? l.HandoffPercent,
                h.MaxHandoffs ?? l.MaxHandoffs)),

            // Handoff: testCommands is a list, so a higher layer's replaces the lower one
            MergeObjects(lower.Handoff, higher.Handoff, (l, h) => new HandoffSettings(h.TestCommands ?? l.TestCommands)),

            // Agents: runners merge entry by entry, names matched ordinally, a higher layer's entry winning; routing's policy
            // is a scalar, and its deniedProviders lists are joined like search.sensitiveFiles, so no layer removes an entry;
            // claude's and questions' keys are scalars
            MergeObjects(lower.Agents, higher.Agents, (l, h) => new AgentsSettings(
                MergeRunners(l.Runners, h.Runners),
                MergeObjects(l.Routing, h.Routing, (lr, hr) => new RoutingSettings(
                    hr.Policy ?? lr.Policy,
                    UnionPatterns(lr.DeniedProviders, hr.DeniedProviders))),
                MergeObjects(l.Claude, h.Claude, (lc, hc) => new ClaudeRunnerSettings(
                    hc.Interactive ?? lc.Interactive,
                    hc.IdleMinutes ?? lc.IdleMinutes)),
                MergeObjects(l.Questions, h.Questions, (lq, hq) => new QuestionSettings(
                    hq.TimeoutMinutes ?? lq.TimeoutMinutes,
                    hq.MaxPerWindow ?? lq.MaxPerWindow)))),

            // Lsp: a server entry replaces the lower entry for the same id (ids matched ignoring case), as for MCP servers
            MergeObjects(lower.Lsp, higher.Lsp, (l, h) => new LspSettings(MergeDictionary(l.Servers, h.Servers), h.Timeout ?? l.Timeout)),

            // Logging: logLevel merges entry by entry (categories matched ignoring case), a higher layer's entry winning
            MergeObjects(lower.Logging, higher.Logging, (l, h) => new LoggingSettings(MergeDictionary(l.LogLevel, h.LogLevel), h.File ?? l.File)),

            // Editor: variable is a scalar, so a higher layer's replaces the lower one
            MergeObjects(lower.Editor, higher.Editor, (l, h) => new EditorSettings(h.Variable ?? l.Variable)),

            // Tmux: enabled and statusPane are scalars, so a higher layer's replaces the lower one
            MergeObjects(lower.Tmux, higher.Tmux, (l, h) => new TmuxSettings(h.Enabled ?? l.Enabled, h.StatusPane ?? l.StatusPane)),

            // Chat: every key is a scalar, so a higher layer's replaces the lower one
            MergeObjects(lower.Chat, higher.Chat, (l, h) => new ChatSettings(
                h.MaxMessageChars ?? l.MaxMessageChars,
                h.MaxMessages ?? l.MaxMessages,
                h.MaxDeliveryMessages ?? l.MaxDeliveryMessages,
                h.MaxWakeRuns ?? l.MaxWakeRuns)),

            // Herdr: enabled is a scalar, so a higher layer's replaces the lower one
            MergeObjects(lower.Herdr, higher.Herdr, (l, h) => new HerdrSettings(h.Enabled ?? l.Enabled)),
            higher.Effort ?? lower.Effort
        );
    }

    /// <summary><c>agents.runners</c> merged entry by entry, names matched ordinally, a higher layer's entry winning.</summary>
    private static Dictionary<string, string>? MergeRunners(Dictionary<string, string>? lower, Dictionary<string, string>? higher)
    {
        if (lower == null || higher == null)
        {
            return higher ?? lower;
        }

        var runners = new Dictionary<string, string>(lower, StringComparer.Ordinal);
        foreach (var (name, runner) in higher)
        {
            runners[name] = runner;
        }

        return runners;
    }

    /// <summary>The higher layer's object over the lower one: either alone as it is, both through <paramref name="merge" />.</summary>
    private static T? MergeObjects<T>(T? lower, T? higher, Func<T, T, T> merge) where T : class
    {
        if (lower == null)
        {
            return higher;
        }

        if (higher == null)
        {
            return lower;
        }

        return merge(lower, higher);
    }

    /// <summary><c>tools.bash</c> and <c>tools.powershell</c>, which have the same keys.</summary>
    private static T? MergeShellTool<T>(T? lower, T? higher, Func<int?, IReadOnlyList<string>?, T> create)
        where T : class, IShellToolSettings
    {
        return MergeObjects(lower, higher, (l, h) => create(h.Timeout ?? l.Timeout, h.ReadOnlyPrefixes ?? l.ReadOnlyPrefixes));
    }

    /// <summary>
    ///     The <c>profiles</c> lists merged by name, ignoring case: a higher layer's profile replaces the same-named lower one
    ///     whole and in its place, and the names new to the higher layer follow in that layer's order.
    /// </summary>
    private static List<Profile>? MergeProfiles(List<Profile>? lower, List<Profile>? higher)
    {
        if (lower == null || higher == null)
        {
            return higher ?? lower;
        }

        var result = new List<Profile>(lower);
        foreach (var profile in higher)
        {
            var index = result.FindIndex(p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                result[index] = profile;
            }
            else
            {
                result.Add(profile);
            }
        }

        return result;
    }

    /// <summary>
    ///     A named map merged entry by entry, a higher layer's entry replacing the lower one of the same name whole; names
    ///     match by <paramref name="comparer" />, ignoring case unless another is given.
    /// </summary>
    private static Dictionary<string, T>? MergeDictionary<T>(Dictionary<string, T>? lower, Dictionary<string, T>? higher, StringComparer? comparer = null)
    {
        if (lower == null && higher == null)
        {
            return null;
        }

        var result = new Dictionary<string, T>(comparer ?? StringComparer.OrdinalIgnoreCase);

        if (lower != null)
        {
            foreach (var (key, value) in lower)
            {
                result[key] = value;
            }
        }

        if (higher != null)
        {
            foreach (var (key, value) in higher)
            {
                result[key] = value;
            }
        }

        return result;
    }

    /// <summary>
    ///     A tool number a layer sets: a <c>0</c> there (which <c>tools.maxIterations</c> and <c>tools.timeoutSeconds</c>
    ///     allow) counts as unset, so the lower layer's value applies.
    /// </summary>
    private static int? Set(int? value)
    {
        return value is 0 ? null : value;
    }

    /// <summary>
    ///     <c>search.sensitiveFiles</c> and <c>agents.routing.deniedProviders</c> are the exceptions to list replacement:
    ///     layers merge by ordinal union, the lower layer's entries first and duplicates dropped, so no layer can remove a
    ///     lower layer's entry.
    /// </summary>
    private static IReadOnlyList<string>? UnionPatterns(IReadOnlyList<string>? lower, IReadOnlyList<string>? higher)
    {
        if (lower == null && higher == null)
        {
            return null;
        }

        return (lower ?? []).Concat(higher ?? []).Distinct(StringComparer.Ordinal).ToList();
    }

    private static JevSettings? MergeJev(JevSettings? lower, JevSettings? higher)
    {
        return MergeObjects(lower, higher, (l, h) => new JevSettings(
            Enabled: h.Enabled ?? l.Enabled,
            Timeout: h.Timeout ?? l.Timeout,
            Preview: h.Preview ?? l.Preview,
            Model: h.Model ?? l.Model,
            ApiKey: h.ApiKey ?? l.ApiKey,
            Search: MergeObjects(l.Search, h.Search, (lg, hg) => new JevSearchSettings(MergeJevPoint(lg.Rerank, hg.Rerank))),
            Subagent: MergeObjects(l.Subagent, h.Subagent, (lg, hg) => new JevSubagentSettings(MergeJevPoint(lg.Route, hg.Route))),
            Skill: MergeObjects(l.Skill, h.Skill, (lg, hg) => new JevSkillSettings(MergeJevPoint(lg.Hint, hg.Hint))),
            Hook: MergeObjects(l.Hook, h.Hook, (lg, hg) => new JevHookSettings(MergeJevPoint(lg.AskBrake, hg.AskBrake))),
            Claude: MergeObjects(l.Claude, h.Claude, (lg, hg) => new JevClaudeSettings(MergeJevPoint(lg.Dialog, hg.Dialog))),
            Input: MergeObjects(l.Input, h.Input, (lg, hg) => new JevInputSettings(MergeJevPoint(lg.Escalate, hg.Escalate), MergeJevPoint(lg.Reply, hg.Reply)))));
    }

    private static JevDecisionPointSettings? MergeJevPoint(JevDecisionPointSettings? lower, JevDecisionPointSettings? higher)
    {
        return MergeObjects(lower, higher, (l, h) => new JevDecisionPointSettings(h.Threshold ?? l.Threshold, h.Enabled ?? l.Enabled));
    }

    private static McpSettings? MergeMcp(McpSettings? lower, McpSettings? higher)
    {
        return MergeObjects(lower, higher, (l, h) => new McpSettings(MergeDictionary(l.Servers, h.Servers), h.ConnectTimeout ?? l.ConnectTimeout));
    }

    private static HookSettings? MergeHooksInternal(HookSettings? lower, HookSettings? higher)
    {
        return MergeObjects(lower, higher, (l, h) => new HookSettings(
            !string.IsNullOrEmpty(h.AskDefault) ? h.AskDefault : l.AskDefault,
            h.MaxStopContinuations ?? l.MaxStopContinuations,
            ConcatHookLists(h.SessionStart, l.SessionStart),
            ConcatHookLists(h.UserPromptSubmit, l.UserPromptSubmit),
            ConcatHookLists(h.PreToolUse, l.PreToolUse),
            ConcatHookLists(h.PostToolUse, l.PostToolUse),
            ConcatHookLists(h.Stop, l.Stop),
            ConcatHookLists(h.SubagentStop, l.SubagentStop)));
    }

    private static List<HookMatcherEntry>? ConcatHookLists(List<HookMatcherEntry>? higher, List<HookMatcherEntry>? lower)
    {
        if (higher == null && lower == null)
        {
            return null;
        }

        var list = new List<HookMatcherEntry>();
        if (higher != null)
        {
            list.AddRange(higher);
        }

        if (lower != null)
        {
            list.AddRange(lower);
        }

        return list;
    }

    /// <summary>
    ///     The hooks of the Claude settings file at <paramref name="claudeSettingsPath" />; null when there is no file or it
    ///     has none. A file that cannot be read or parsed is reported and has none.
    /// </summary>
    private HookSettings? LoadClaudeHooks(string claudeSettingsPath, TextWriter? stderr)
    {
        if (!File.Exists(claudeSettingsPath))
        {
            return null;
        }

        try
        {
            var hooks = ReadClaudeHooks(claudeSettingsPath);
            logger.SettingsFileLoaded(claudeSettingsPath);

            return hooks;
        }
        catch (Exception ex)
        {
            WarnClaudeHooksFailure(claudeSettingsPath, ex, stderr);
        }

        return null;
    }

    /// <summary>
    ///     The first <c>hooks</c> key of a Claude settings file, matched ignoring case, without the keys only CodeNinja
    ///     settings set (<c>askDefault</c>, <c>maxStopContinuations</c>).
    /// </summary>
    /// <exception cref="JsonException">The root or <c>hooks</c> is not a JSON object, or the file is not valid JSON.</exception>
    private static HookSettings? ReadClaudeHooks(string claudeSettingsPath)
    {
        var json = File.ReadAllText(claudeSettingsPath);
        using var document = JsonDocument.Parse(json);

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Root element must be a JSON object.");
        }

        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!string.Equals(property.Name, "hooks", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Property 'hooks' must be a JSON object.");
            }

            var hooks = property.Value.Deserialize(SettingsJsonContext.Read.HookSettings);

            if (hooks != null)
            {
                return hooks with { AskDefault = null, MaxStopContinuations = null };
            }
        }

        return null;
    }

    private void WarnClaudeHooksFailure(string claudeSettingsPath, Exception ex, TextWriter? stderr)
    {
        try
        {
            var fullPath = Path.GetFullPath(claudeSettingsPath);
            var writer = stderr ?? Console.Error;
            writer.WriteLine($"Warning: Failed to parse Claude settings file '{DisplayText.Safe(claudeSettingsPath)}' (key 'hooks'): {DisplayText.Safe(ex.Message)}");
            logger.ClaudeHooksUnreadable(DisplayText.Safe(fullPath), "hooks", DisplayText.Safe(ex.Message));
        }
        catch
        {
            // Defensive: logging failures must never break non-fatal loading
        }
    }

    private static Settings MergeHooks(Settings settings, HookSettings claudeHooks)
    {
        var mergedHooks = MergeHooksInternal(settings.Hooks, claudeHooks);

        return settings with { Hooks = mergedHooks };
    }
}
