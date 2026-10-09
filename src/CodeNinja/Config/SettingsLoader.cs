using System.Text.Json;

namespace CodeNinja.Config;

/// <summary>
///     Loads and merges layered settings files with XDG path resolution, strict validation, and AD-13 merge rules.
/// </summary>
public static class SettingsLoader
{
    /// <summary>The <c>diagnostics</c> kind of an ignored project settings key.</summary>
    private const string SettingsWarningKind = "settings-warning";

    /// <summary>The <c>reason</c> of a <see cref="SettingsWarningKind" /> record for a key only user settings may set.</summary>
    private const string UserSettingsOnlyReason = "user-settings-only";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> McpServerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "command", "url", "type", "access", "args", "env", "headers", "readOnlyHint", "tools"
    };

    /// <summary>
    ///     Loads the resolved settings for a project repository.
    ///     Precedence: CLI flags > project local > project > user XDG > defaults.
    ///     Concatenates hooks in precedence order, positioning each .claude layer directly below its CodeNinja counterpart.
    ///     Project layers may only turn Jev off: their <c>jev.enabled: true</c>, <c>jev.&lt;point&gt;.enabled: true</c> and
    ///     non-empty <c>jev.apiKey</c> are ignored with a stderr warning and a <c>settings-warning</c> diagnostics record.
    /// </summary>
    public static Settings Load(
        string projectRoot,
        Settings? cliOverrides = null,
        string? xdgConfigHomeOverride = null,
        string? userHomeOverride = null,
        TextWriter? stderr = null,
        IHookDiagnostics? diagnostics = null)
    {
        // 1. Built-in defaults
        var settings = BuiltInProfiles.GetDefaultSettings();

        // 2. Discover CodeNinja layers
        var userConfigPath = ResolveUserConfigPath(xdgConfigHomeOverride, userHomeOverride);
        var userSettings = File.Exists(userConfigPath)
            ? LoadAndValidateSettingsFile(userConfigPath)
            : null;

        var projectConfigPath = Path.Combine(projectRoot, ".codeninja", "settings.json");
        var projectSettings = File.Exists(projectConfigPath)
            ? LoadAndValidateSettingsFile(projectConfigPath)
            : null;

        var localConfigPath = Path.Combine(projectRoot, ".codeninja", "settings.local.json");
        var localSettings = File.Exists(localConfigPath)
            ? LoadAndValidateSettingsFile(localConfigPath)
            : null;

        // Project layers may only lower Jev's enablement, never raise it or supply its key (AD-13, Story 9.1).
        var jevHintShown = false;
        if (projectSettings != null)
            projectSettings = WithProjectJevBraked(projectSettings, projectConfigPath, userConfigPath,
                ref jevHintShown, stderr, diagnostics);

        if (localSettings != null)
            localSettings = WithProjectJevBraked(localSettings, localConfigPath, userConfigPath,
                ref jevHintShown, stderr, diagnostics);

        // Determine effective claude.hooks toggle across CodeNinja tiers & CLI
        var claudeHooksEnabled = settings.Claude?.Hooks ?? true;
        if (userSettings?.Claude?.Hooks != null) claudeHooksEnabled = userSettings.Claude.Hooks.Value;
        if (projectSettings?.Claude?.Hooks != null) claudeHooksEnabled = projectSettings.Claude.Hooks.Value;
        if (localSettings?.Claude?.Hooks != null) claudeHooksEnabled = localSettings.Claude.Hooks.Value;
        if (cliOverrides?.Claude?.Hooks != null) claudeHooksEnabled = cliOverrides.Claude.Hooks.Value;

        // Claude hook paths across tiers
        var home = userHomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var userClaudePath = Path.Combine(home, ".claude", "settings.json");
        var projectClaudePath = Path.Combine(projectRoot, ".claude", "settings.json");
        var localClaudePath = Path.Combine(projectRoot, ".claude", "settings.local.json");

        // Merge in ascending precedence order (lowest to highest):
        // Each higher layer's hooks are prepended to the merged list.
        var current = settings;

        // Tier 6: User Claude (~/.claude/settings.json)
        if (claudeHooksEnabled && File.Exists(userClaudePath))
        {
            var userClaudeHooks = LoadClaudeHooks(userClaudePath, stderr, diagnostics);
            if (userClaudeHooks != null) current = MergeHooks(current, userClaudeHooks);
        }

        // Tier 5: User XDG ($XDG_CONFIG_HOME/codeninja/settings.json)
        if (userSettings != null) current = MergeSettings(current, userSettings);

        // Tier 4: Project Claude (.claude/settings.json)
        if (claudeHooksEnabled && File.Exists(projectClaudePath))
        {
            var projectClaudeHooks = LoadClaudeHooks(projectClaudePath, stderr, diagnostics);
            if (projectClaudeHooks != null) current = MergeHooks(current, projectClaudeHooks);
        }

        // Tier 3: Project (.codeninja/settings.json)
        if (projectSettings != null) current = MergeSettings(current, projectSettings);

        // Tier 2: Project local Claude (.claude/settings.local.json)
        if (claudeHooksEnabled && File.Exists(localClaudePath))
        {
            var localClaudeHooks = LoadClaudeHooks(localClaudePath, stderr, diagnostics);
            if (localClaudeHooks != null) current = MergeHooks(current, localClaudeHooks);
        }

        // Tier 1: Project local (.codeninja/settings.local.json)
        if (localSettings != null) current = MergeSettings(current, localSettings);

        // Tier 0: CLI flags on top
        if (cliOverrides != null) current = MergeSettings(current, cliOverrides);

        var (mcp, _, _) = ApplyProjectMcpFile(current.Mcp, projectRoot, stderr, diagnostics);
        if (!ReferenceEquals(mcp, current.Mcp)) current = current with { Mcp = mcp };

        return current;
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
    ///     and the names it skips for an unknown key, so no server of that name is configured. Both sets ignore case, have no
    ///     name in common, and are empty without the file.
    /// </returns>
    /// <exception cref="SettingsValidationException">The file is invalid.</exception>
    internal static (McpSettings? Mcp, IReadOnlySet<string> Native, IReadOnlySet<string> Skipped) ApplyProjectMcpFile(
        McpSettings? mcp, string projectRoot, TextWriter? stderr, IHookDiagnostics? diagnostics)
    {
        var mcpPath = Path.Combine(projectRoot, ".mcp.json");
        if (!File.Exists(mcpPath))
        {
            var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            return (mcp, none, none);
        }

        var (native, skipped) = LoadProjectMcpFileCore(mcpPath, stderr, diagnostics);
        var names = new HashSet<string>(native.Servers?.Keys ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        return (MergeMcp(RemoveMcpServers(mcp, skipped), native), names, skipped);
    }

    /// <summary>
    ///     The brake-only rule for a project layer (<c>.codeninja/settings.json</c> or <c>.codeninja/settings.local.json</c>):
    ///     removes <c>jev.enabled: true</c>, every <c>jev.&lt;point&gt;.enabled: true</c> and a non-empty <c>jev.apiKey</c>,
    ///     so only user settings and the built-in defaults can turn Jev or a point on or supply the key. Each file is
    ///     normalized by presence, so a set value here means this file set it. Each removed key gets one stderr warning and one
    ///     <see cref="SettingsWarningKind" /> record, in the order <c>jev.enabled</c>, <c>jev.apiKey</c>, then the points; the
    ///     first ignored <c>jev.enabled: true</c> of a load also prints a hint naming the user settings file. Disabling values
    ///     (<c>false</c>, <c>"apiKey": ""</c>) pass through. The key's value is never shown.
    /// </summary>
    internal static Settings WithProjectJevBraked(Settings settings, string filePath, string userConfigPath,
        ref bool hintShown, TextWriter? stderr, IHookDiagnostics? diagnostics)
    {
        var jev = settings.Jev;

        if (jev == null) return settings;

        if (jev.Enabled == true)
        {
            jev = jev with { Enabled = null };
            WarnIgnoredJevKey(filePath, "jev.enabled", "turn Jev on", stderr, diagnostics);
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
            WarnIgnoredJevKey(filePath, "jev.apiKey", "set the Jev key", stderr, diagnostics);
        }

        // Points in JevPoint order: search.rerank, subagent.route, skill.hint, hook.askBrake.
        if (jev.Search?.Rerank?.Enabled == true)
        {
            jev = jev with { Search = jev.Search with { Rerank = jev.Search.Rerank with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.search.rerank.enabled", "turn a Jev decision point on", stderr, diagnostics);
        }

        if (jev.Subagent?.Route?.Enabled == true)
        {
            jev = jev with { Subagent = jev.Subagent with { Route = jev.Subagent.Route with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.subagent.route.enabled", "turn a Jev decision point on", stderr, diagnostics);
        }

        if (jev.Skill?.Hint?.Enabled == true)
        {
            jev = jev with { Skill = jev.Skill with { Hint = jev.Skill.Hint with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.skill.hint.enabled", "turn a Jev decision point on", stderr, diagnostics);
        }

        if (jev.Hook?.AskBrake?.Enabled == true)
        {
            jev = jev with { Hook = jev.Hook with { AskBrake = jev.Hook.AskBrake with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.hook.askBrake.enabled", "turn a Jev decision point on", stderr, diagnostics);
        }

        return ReferenceEquals(jev, settings.Jev) ? settings : settings with { Jev = jev };
    }

    private static void WarnIgnoredJevKey(string filePath, string key, string action, TextWriter? stderr,
        IHookDiagnostics? diagnostics)
    {
        var file = DisplayText.Safe(filePath);
        WriteDisplayLine(stderr, $"warning: ignoring '{key}' in '{file}': only user settings can {action}");
        try
        {
            diagnostics?.Write(SettingsWarningKind, new { file, key, reason = UserSettingsOnlyReason });
        }
        catch
        {
            // Defensive: logging failures must never break non-fatal loading
        }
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

    /// <summary>
    ///     Loads native <c>.mcp.json</c>. Syntax and type errors are strict, as are server names in one
    ///     <c>mcpServers</c> object that differ only in letter case; a server definition with a key CodeNinja does
    ///     not understand (e.g. written for another tool) is skipped with a warning.
    /// </summary>
    public static McpSettings LoadProjectMcpFile(string filePath, TextWriter? stderr = null,
        IHookDiagnostics? diagnostics = null)
    {
        return LoadProjectMcpFileCore(filePath, stderr, diagnostics).Settings;
    }

    /// <summary>
    ///     Loads native <c>.mcp.json</c> and also returns the names of servers skipped for an unknown key
    ///     (excluding names later redefined validly in the same document).
    /// </summary>
    private static (McpSettings Settings, HashSet<string> Skipped) LoadProjectMcpFileCore(string filePath,
        TextWriter? stderr, IHookDiagnostics? diagnostics)
    {
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
            Dictionary<string, McpServerSettings>? servers = null;
            foreach (var property in Properties(filePath, "root", document.RootElement))
            {
                if (property.Name != "mcpServers")
                {
                    var label = DisplayText.Safe(property.Name);

                    throw new SettingsValidationException(filePath, label, $"Unknown key '{label}'");
                }

                CheckValueKind(filePath, property.Name, property.Value, JsonValueKind.Object);
                servers = new Dictionary<string, McpServerSettings>();
                skipped.Clear();

                // Case-only name clashes are checked before any server is skipped, so a rejected file emits
                // no skip warnings or diagnostics records.
                var spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var server in Properties(filePath, "mcpServers", property.Value))
                    if (!spellings.TryAdd(server.Name, server.Name) && spellings[server.Name] != server.Name)
                    {
                        var name = DisplayText.Safe(server.Name);

                        throw new SettingsValidationException(filePath, $"mcpServers.{name}",
                            $"Server name '{name}' differs only in letter case from '{DisplayText.Safe(spellings[server.Name])}'");
                    }

                foreach (var server in Properties(filePath, "mcpServers", property.Value))
                {
                    var key = $"mcpServers.{DisplayText.Safe(server.Name)}";
                    CheckValueKind(filePath, key, server.Value, JsonValueKind.Object);

                    // Lazy: names after the first unknown key of a skipped server are never read.
                    var unknown = Properties(filePath, key, server.Value).Select(p => p.Name)
                        .FirstOrDefault(name => !McpServerKeys.Contains(name));

                    if (unknown is not null)
                    {
                        string name = DisplayText.Safe(server.Name), field = DisplayText.Safe(unknown);
                        var file = DisplayText.Safe(filePath);
                        (stderr ?? Console.Error).WriteLine(
                            $"warning: MCP server '{name}' in '{file}' has unknown key '{field}'; continuing without it");

                        diagnostics?.Write("mcp", new { server = name, reason = "unknown-key", key = field, file });
                        servers.Remove(server.Name);
                        skipped.Add(server.Name);

                        continue;
                    }

                    ValidateMcpServerObject(filePath, key, server.Value);
                    McpServerSettings definition;
                    try
                    {
                        definition = server.Value.Deserialize<McpServerSettings>(JsonOptions)!;
                    }
                    catch (JsonException ex)
                    {
                        throw new SettingsValidationException(filePath, key, ex.Message);
                    }

                    servers[server.Name] = definition;
                    skipped.Remove(server.Name);
                }
            }

            return (new McpSettings(servers), skipped);
        }
    }

    /// <summary>
    ///     Removes servers whose names match <paramref name="names" /> case-insensitively, the same rule the
    ///     merged server map uses. Does not rely on the lower map's comparer, which may be ordinal.
    /// </summary>
    private static McpSettings? RemoveMcpServers(McpSettings? mcp, IReadOnlyCollection<string> names)
    {
        if (mcp?.Servers is null || names.Count == 0) return mcp;
        var remove = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

        if (!mcp.Servers.Keys.Any(remove.Contains)) return mcp;
        var servers = new Dictionary<string, McpServerSettings>(mcp.Servers.Comparer);
        foreach (var kvp in mcp.Servers)
            if (!remove.Contains(kvp.Key))
                servers[kvp.Key] = kvp.Value;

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
        var xdgConfigHome = !string.IsNullOrWhiteSpace(xdgConfigHomeOverride) ? xdgConfigHomeOverride
            : string.IsNullOrWhiteSpace(userHomeOverride) ? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")
            : null;

        if (!string.IsNullOrWhiteSpace(xdgConfigHome) && Path.IsPathFullyQualified(xdgConfigHome)) return Path.Combine(xdgConfigHome, "codeninja", "settings.json");

        var home = userHomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.Combine(home, ".config", "codeninja", "settings.json");
    }

    /// <summary>
    ///     Loads a settings file and strictly validates that it contains no unknown keys or invalid value types.
    /// </summary>
    public static Settings LoadAndValidateSettingsFile(string filePath)
    {
        var jsonText = File.ReadAllText(filePath);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonText);
        }
        catch (JsonException ex)
        {
            throw new SettingsValidationException(filePath, "syntax", ex.Message);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new SettingsValidationException(filePath, "root", "Root must be a JSON object");

            ValidateRootElement(filePath, doc.RootElement);

            try
            {
                var settings = JsonSerializer.Deserialize<Settings>(jsonText, JsonOptions) ?? new Settings();

                return WithUnsetKeysNormalized(settings, doc.RootElement);
            }
            catch (JsonException ex)
            {
                var key = ex.Path ?? "unknown";

                throw new SettingsValidationException(filePath, key, ex.Message);
            }
        }
    }

    private static Settings WithUnsetKeysNormalized(Settings settings, JsonElement root)
    {
        settings = WithUnsetToolKeysZeroed(settings, root);
        settings = WithUnsetHookKeysNormalized(settings, root);
        settings = WithUnsetClaudeKeysNormalized(settings, root);
        settings = WithUnsetJevKeysNormalized(settings, root);
        settings = WithUnsetSearchKeysNormalized(settings, root);
        settings = WithUnsetCodeIntelKeysNormalized(settings, root);

        return settings;
    }

    private static Settings WithUnsetSearchKeysNormalized(Settings settings, JsonElement root)
    {
        if (settings.Search == null) return settings;

        JsonElement? searchElement = null;
        foreach (var property in root.EnumerateObject())
            if (string.Equals(property.Name, "search", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Object)
                searchElement = property.Value;

        if (searchElement == null) return settings;

        var hasRespectIgnore = false;
        foreach (var property in searchElement.Value.EnumerateObject())
            if (string.Equals(property.Name, "respectIgnore", StringComparison.OrdinalIgnoreCase))
            {
                hasRespectIgnore = true;

                break;
            }

        return settings with
        {
            Search = settings.Search with { RespectIgnore = hasRespectIgnore ? settings.Search.RespectIgnore : null }
        };
    }

    private static Settings WithUnsetCodeIntelKeysNormalized(Settings settings, JsonElement root)
    {
        if (settings.CodeIntel == null) return settings;

        JsonElement? codeIntelElement = null;
        foreach (var property in root.EnumerateObject())
            if (string.Equals(property.Name, "codeIntel", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Object)
                codeIntelElement = property.Value;

        if (codeIntelElement == null) return settings;

        var hasRepoMapTokens = false;
        foreach (var property in codeIntelElement.Value.EnumerateObject())
            if (string.Equals(property.Name, "repoMapTokens", StringComparison.OrdinalIgnoreCase))
            {
                hasRepoMapTokens = true;

                break;
            }

        return settings with
        {
            CodeIntel = new CodeIntelSettings(
                hasRepoMapTokens ? settings.CodeIntel.RepoMapTokens : null
            )
        };
    }

    /// <summary>
    ///     Record defaults would make a file that sets one <c>tools.*</c> key override the others with their defaults.
    ///     Keys the file does not set become 0, the merge's "unset" sentinel, so lower layers (ultimately the defaults) win.
    /// </summary>
    private static Settings WithUnsetToolKeysZeroed(Settings settings, JsonElement root)
    {
        if (settings.Tools == null) return settings;

        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in root.EnumerateObject())
            if (string.Equals(property.Name, "tools", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Object)
                foreach (var toolProperty in property.Value.EnumerateObject())
                    present.Add(toolProperty.Name);

        var tools = settings.Tools;

        return settings with
        {
            Tools = new ToolSettings(
                present.Contains("maxResultChars") ? tools.MaxResultChars : 0,
                present.Contains("maxIterations") ? tools.MaxIterations : 0,
                present.Contains("timeoutSeconds") ? tools.TimeoutSeconds : 0,
                tools.Bash,
                tools.Shell,
                tools.PowerShell)
        };
    }

    private static Settings WithUnsetHookKeysNormalized(Settings settings, JsonElement root)
    {
        if (settings.Hooks == null) return settings;

        var hasHooks = false;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in root.EnumerateObject())
            if (string.Equals(property.Name, "hooks", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Object)
            {
                hasHooks = true;
                foreach (var hookProp in property.Value.EnumerateObject()) present.Add(hookProp.Name);
            }

        if (!hasHooks) return settings;

        var hooks = settings.Hooks;

        return settings with
        {
            Hooks = hooks with
            {
                AskDefault = present.Contains("askDefault") ? hooks.AskDefault : null,
                MaxStopContinuations = present.Contains("maxStopContinuations") ? hooks.MaxStopContinuations : null
            }
        };
    }

    private static Settings WithUnsetClaudeKeysNormalized(Settings settings, JsonElement root)
    {
        if (settings.Claude == null) return settings;

        var hasClaude = false;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in root.EnumerateObject())
            if (string.Equals(property.Name, "claude", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Object)
            {
                hasClaude = true;
                foreach (var claudeProp in property.Value.EnumerateObject()) present.Add(claudeProp.Name);
            }

        if (!hasClaude) return settings;

        var claude = settings.Claude;

        return settings with
        {
            Claude = new ClaudeSettings(
                present.Contains("hooks") ? claude.Hooks : null,
                present.Contains("skills") ? claude.Skills : null,
                present.Contains("agents") ? claude.Agents : null
            )
        };
    }

    /// <summary>
    ///     Record defaults would make a file that sets one <c>jev.*</c> key override the others with their defaults.
    ///     Scalar keys the file does not set become null so lower layers (ultimately the built-in defaults) win.
    ///     Point groups and decision points deserialize to null when absent; their inner keys are merged by presence in
    ///     <c>MergeJev</c> and <c>MergeJevPoint</c>.
    /// </summary>
    private static Settings WithUnsetJevKeysNormalized(Settings settings, JsonElement root)
    {
        if (settings.Jev == null) return settings;

        var hasJev = false;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in root.EnumerateObject())
            if (string.Equals(property.Name, "jev", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Object)
            {
                hasJev = true;
                foreach (var jevProp in property.Value.EnumerateObject()) present.Add(jevProp.Name);
            }

        if (!hasJev) return settings;

        var jev = settings.Jev;

        return settings with
        {
            Jev = jev with
            {
                Timeout = present.Contains("timeout") ? jev.Timeout : null,
                Preview = present.Contains("preview") ? jev.Preview : null,
                Model = present.Contains("model") ? jev.Model : null,
                ApiKey = present.Contains("apiKey") ? jev.ApiKey : null
            }
        };
    }

    private static void ValidateRootElement(string filePath, JsonElement element)
    {
        foreach (var property in Properties(filePath, "root", element))
        {
            var propName = property.Name;
            switch (propName.ToLowerInvariant())
            {
                case "defaultprofile":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.String);

                    break;
                case "profiles":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateProfilesObject(filePath, property.Value);

                    break;
                case "providers":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateProvidersObject(filePath, property.Value);

                    break;
                case "tools":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateToolsObject(filePath, property.Value);

                    break;
                case "hooks":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateHooksObject(filePath, property.Value);

                    break;
                case "jev":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateJevObject(filePath, property.Value);

                    break;
                case "mcp":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateMcpObject(filePath, property.Value);

                    break;
                case "codeintel":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateCodeIntelObject(filePath, property.Value);

                    break;
                case "search":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateSearchObject(filePath, property.Value);

                    break;
                case "claude":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateClaudeObject(filePath, property.Value);

                    break;
                case "context":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateContextObject(filePath, property.Value);

                    break;
                case "handoff":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateHandoffObject(filePath, property.Value);

                    break;
                case "agents":
                    CheckValueKind(filePath, propName, property.Value, JsonValueKind.Object);
                    ValidateAgentsObject(filePath, property.Value);

                    break;
                default:
                    throw new SettingsValidationException(filePath, propName, $"Unknown key '{propName}'");
            }
        }
    }

    private static void ValidateToolsObject(string filePath, JsonElement element)
    {
        foreach (var property in Properties(filePath, "tools", element))
        {
            var key = $"tools.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "maxresultchars":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var maxResultChars) ||
                        maxResultChars <= 0)
                        throw new SettingsValidationException(filePath, key, $"Expected a positive integer for key '{key}'");

                    break;
                case "maxiterations":
                case "timeoutseconds":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.Number);

                    break;
                case "bash":
                case "powershell":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.Object);
                    ValidateShellToolObject(filePath, key, property.Value);

                    break;
                case "shell":
                    if (property.Value.ValueKind != JsonValueKind.String ||
                        ReadString(filePath, key, property.Value) is not (Shells.Bash or Shells.PowerShell))
                        throw new SettingsValidationException(filePath, key,
                            $"Expected '{Shells.Bash}' or '{Shells.PowerShell}' for key '{key}'");

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    /// <summary>
    ///     <c>tools.bash</c> and <c>tools.powershell</c>: a positive <c>timeout</c> in seconds and <c>readOnlyPrefixes</c>.
    /// </summary>
    private static void ValidateShellToolObject(string filePath, string parentKey, JsonElement element)
    {
        foreach (var property in Properties(filePath, parentKey, element))
        {
            var key = $"{parentKey}.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "timeout":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var timeout) ||
                        timeout <= 0)
                        throw new SettingsValidationException(filePath, key, $"Expected a positive integer (seconds) for key '{key}'");

                    break;
                case "readonlyprefixes":
                    if (property.Value.ValueKind != JsonValueKind.Array ||
                        property.Value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(ReadString(filePath, key, item))))
                        throw new SettingsValidationException(filePath, key, $"Expected an array of non-empty strings for key '{key}'");

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    private static void ValidateSearchObject(string filePath, JsonElement element)
    {
        foreach (var property in Properties(filePath, "search", element))
        {
            var key = $"search.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "respectignore":
                    CheckBooleanValue(filePath, key, property.Value);

                    break;
                case "sensitivefiles":
                    if (property.Value.ValueKind != JsonValueKind.Array ||
                        property.Value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(ReadString(filePath, key, item))))
                        throw new SettingsValidationException(filePath, key, $"Expected an array of non-empty strings for key '{key}'");

                    if (property.Value.EnumerateArray().Any(item => item.GetString()!.StartsWith('!')))
                        throw new SettingsValidationException(filePath, key,
                            $"A pattern in '{key}' starts with '!'; patterns can only be added, never removed");

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    private static void ValidateClaudeObject(string filePath, JsonElement element)
    {
        foreach (var property in Properties(filePath, "claude", element))
        {
            var key = $"claude.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "hooks":
                case "skills":
                case "agents":
                    CheckBooleanValue(filePath, key, property.Value);

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    private static void ValidateContextObject(string filePath, JsonElement element)
    {
        foreach (var property in Properties(filePath, "context", element))
        {
            var key = $"context.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "warnpercent":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var warnPercent) ||
                        warnPercent < 1 || warnPercent > 100)
                        throw new SettingsValidationException(filePath, key, $"Expected an integer from 1 to 100 for key '{key}'");

                    break;
                case "handoffpercent":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var handoffPercent) ||
                        handoffPercent < 1 || handoffPercent > 100)
                        throw new SettingsValidationException(filePath, key, $"Expected an integer from 1 to 100 for key '{key}'");

                    break;
                case "maxhandoffs":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var maxHandoffs) ||
                        maxHandoffs < 0 || maxHandoffs > 100)
                        throw new SettingsValidationException(filePath, key, $"Expected an integer from 0 to 100 for key '{key}'");

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    private static void ValidateHandoffObject(string filePath, JsonElement element)
    {
        foreach (var property in Properties(filePath, "handoff", element))
        {
            var key = $"handoff.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "testcommands":
                    if (property.Value.ValueKind != JsonValueKind.Array ||
                        property.Value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(ReadString(filePath, key, item))))
                        throw new SettingsValidationException(filePath, key, $"Expected an array of non-empty strings for key '{key}'");

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    /// <summary>
    ///     <c>agents.runners</c>: an object whose values are each one of <see cref="AgentsSettings.RunnerValues" />, matched
    ///     exactly; an entry's key is <c>agents.runners.&lt;name&gt;</c>. Names are not checked here, since agent types are
    ///     discovered later.
    /// </summary>
    private static void ValidateAgentsObject(string filePath, JsonElement element)
    {
        foreach (var property in Properties(filePath, "agents", element))
        {
            var key = $"agents.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "runners":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.Object);
                    foreach (var entry in Properties(filePath, key, property.Value))
                    {
                        var entryKey = $"{key}.{entry.Name}";
                        if (entry.Value.ValueKind != JsonValueKind.String ||
                            !AgentsSettings.RunnerValues.Contains(ReadString(filePath, entryKey, entry.Value)))
                            throw new SettingsValidationException(filePath, entryKey,
                                $"Expected {QuotedChoices(AgentsSettings.RunnerValues)} for key '{entryKey}'");
                    }

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    private static void ValidateCodeIntelObject(string filePath, JsonElement element)
    {
        foreach (var property in Properties(filePath, "codeIntel", element))
        {
            var key = $"codeIntel.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "repomaptokens":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.Number);

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    private static void ValidateJevObject(string filePath, JsonElement element)
    {
        foreach (var property in Properties(filePath, "jev", element))
        {
            var key = $"jev.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "timeout":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var timeout) ||
                        timeout <= 0)
                        throw new SettingsValidationException(filePath, key, $"Expected a positive integer (seconds) for key '{key}'");

                    break;
                case "enabled":
                case "preview":
                    CheckBooleanValue(filePath, key, property.Value);

                    break;
                case "model":
                case "apikey":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.String);

                    break;
                case "search":
                    ValidateJevGroupObject(filePath, key, property.Value, "rerank");

                    break;
                case "subagent":
                    ValidateJevGroupObject(filePath, key, property.Value, "route");

                    break;
                case "skill":
                    ValidateJevGroupObject(filePath, key, property.Value, "hint");

                    break;
                case "hook":
                    ValidateJevGroupObject(filePath, key, property.Value, "askbrake");

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    private static void ValidateJevGroupObject(string filePath, string groupKey, JsonElement element, string pointName)
    {
        CheckValueKind(filePath, groupKey, element, JsonValueKind.Object);
        foreach (var property in Properties(filePath, groupKey, element))
        {
            var key = $"{groupKey}.{property.Name}";

            if (!string.Equals(property.Name, pointName, StringComparison.OrdinalIgnoreCase)) throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");

            CheckValueKind(filePath, key, property.Value, JsonValueKind.Object);
            ValidateJevPointObject(filePath, key, property.Value);
        }
    }

    private static void ValidateJevPointObject(string filePath, string parentKey, JsonElement element)
    {
        foreach (var property in Properties(filePath, parentKey, element))
        {
            var key = $"{parentKey}.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "threshold":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetDouble(out var threshold) ||
                        double.IsNaN(threshold) || threshold < 0 || threshold > 1)
                        throw new SettingsValidationException(filePath, key, $"Expected a number in [0, 1] for key '{key}'");

                    break;
                case "enabled":
                    CheckBooleanValue(filePath, key, property.Value);

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    private static void ValidateMcpObject(string filePath, JsonElement element)
    {
        foreach (var property in Properties(filePath, "mcp", element))
        {
            var label = DisplayText.Safe(property.Name);
            var key = $"mcp.{label}";
            switch (property.Name.ToLowerInvariant())
            {
                case "connecttimeout":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.Number);

                    if (!property.Value.TryGetInt32(out var timeout) || timeout <= 0)
                        throw new SettingsValidationException(filePath, key, "Must be a positive integer number of seconds");

                    break;
                case "servers":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.Object);

                    // Case-only name clashes within one servers object are rejected (as for .mcp.json): they would
                    // otherwise survive as two servers or collapse into one depending on whether a lower layer has mcp.
                    var spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var server in Properties(filePath, key, property.Value))
                    {
                        if (!spellings.TryAdd(server.Name, server.Name) && spellings[server.Name] != server.Name)
                        {
                            var name = DisplayText.Safe(server.Name);

                            throw new SettingsValidationException(filePath, $"{key}.{name}",
                                $"Server name '{name}' differs only in letter case from '{DisplayText.Safe(spellings[server.Name])}'");
                        }

                        var serverKey = $"{key}.{DisplayText.Safe(server.Name)}";
                        CheckValueKind(filePath, serverKey, server.Value, JsonValueKind.Object);
                        ValidateMcpServerObject(filePath, serverKey, server.Value);
                    }

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{label}'");
            }
        }
    }

    private static void ValidateMcpServerObject(string filePath, string parentKey, JsonElement element)
    {
        foreach (var property in Properties(filePath, parentKey, element))
        {
            var label = DisplayText.Safe(property.Name);
            var key = $"{parentKey}.{label}";
            switch (property.Name.ToLowerInvariant())
            {
                case "command":
                case "url":
                case "type":
                case "access":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.String);

                    break;
                case "args":
                    CheckStringArray(filePath, key, property.Value);

                    break;
                case "env":
                case "headers":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.Object);
                    foreach (var envVar in Properties(filePath, key, property.Value)) CheckValueKind(filePath, $"{key}.{DisplayText.Safe(envVar.Name)}", envVar.Value, JsonValueKind.String);

                    break;
                case "readonlyhint":
                    CheckBooleanValue(filePath, key, property.Value);

                    break;
                case "tools":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.Object);
                    ValidateMcpToolsObject(filePath, key, property.Value);

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{label}'");
            }
        }
    }

    private static void ValidateMcpToolsObject(string filePath, string parentKey, JsonElement element)
    {
        foreach (var property in Properties(filePath, parentKey, element))
        {
            var label = DisplayText.Safe(property.Name);
            var key = $"{parentKey}.{label}";
            switch (property.Name.ToLowerInvariant())
            {
                case "allow":
                case "deny":
                    CheckStringArray(filePath, key, property.Value);

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{label}'");
            }
        }
    }

    private static void ValidateHookMatcherEntries(string filePath, string parentKey, JsonElement array)
    {
        var index = 0;
        foreach (var entry in array.EnumerateArray())
        {
            var entryKey = $"{parentKey}[{index}]";
            CheckValueKind(filePath, entryKey, entry, JsonValueKind.Object);
            foreach (var property in Properties(filePath, entryKey, entry))
            {
                var key = $"{entryKey}.{property.Name}";
                switch (property.Name.ToLowerInvariant())
                {
                    case "matcher":
                        CheckValueKind(filePath, key, property.Value, JsonValueKind.String);

                        break;
                    case "hooks":
                        CheckValueKind(filePath, key, property.Value, JsonValueKind.Array);
                        ValidateHookCommandEntries(filePath, key, property.Value);

                        break;
                    default:
                        throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
                }
            }

            index++;
        }
    }

    private static void ValidateHookCommandEntries(string filePath, string parentKey, JsonElement array)
    {
        var index = 0;
        foreach (var entry in array.EnumerateArray())
        {
            var entryKey = $"{parentKey}[{index}]";
            CheckValueKind(filePath, entryKey, entry, JsonValueKind.Object);
            foreach (var property in Properties(filePath, entryKey, entry))
            {
                var key = $"{entryKey}.{property.Name}";
                switch (property.Name.ToLowerInvariant())
                {
                    case "type":
                    case "command":
                        CheckValueKind(filePath, key, property.Value, JsonValueKind.String);

                        break;
                    case "timeout":
                        CheckValueKind(filePath, key, property.Value, JsonValueKind.Number);

                        break;
                    default:
                        throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
                }
            }

            index++;
        }
    }

    private static void CheckStringArray(string filePath, string key, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array ||
            value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new SettingsValidationException(filePath, key, $"Expected an array of strings for key '{key}'");
    }

    private static void ValidateHooksObject(string filePath, JsonElement element)
    {
        foreach (var property in Properties(filePath, "hooks", element))
        {
            var key = $"hooks.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "askdefault":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.String);
                    var askVal = ReadString(filePath, key, property.Value);

                    if (!string.Equals(askVal, "allow", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(askVal, "deny", StringComparison.OrdinalIgnoreCase))
                        throw new SettingsValidationException(filePath, key, $"'{askVal}' is not supported; askDefault must be 'allow' or 'deny'");

                    break;
                case "maxstopcontinuations":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.Number);

                    if (!property.Value.TryGetInt32(out var maxStopVal) || maxStopVal < 0) throw new SettingsValidationException(filePath, key, $"Expected a non-negative integer for key '{key}'");

                    break;
                case "sessionstart":
                case "userpromptsubmit":
                case "pretooluse":
                case "posttooluse":
                case "stop":
                case "subagentstop":
                    CheckValueKind(filePath, key, property.Value, JsonValueKind.Array);
                    ValidateHookMatcherEntries(filePath, key, property.Value);

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    private static void ValidateProfilesObject(string filePath, JsonElement profilesElement)
    {
        // Case-only name clashes within one profiles object are rejected (as for mcp.servers): the last one would
        // otherwise silently win. Across files a case-only match is an override and stays allowed.
        var spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profileProp in Properties(filePath, "profiles", profilesElement))
        {
            var profileName = profileProp.Name;
            if (!spellings.TryAdd(profileName, profileName) && spellings[profileName] != profileName)
            {
                var name = DisplayText.Safe(profileName);

                throw new SettingsValidationException(filePath, $"profiles.{name}",
                    $"Profile name '{name}' differs only in letter case from '{DisplayText.Safe(spellings[profileName])}'");
            }

            if (profileProp.Value.ValueKind != JsonValueKind.Object) throw new SettingsValidationException(filePath, $"profiles.{profileName}", "Profile must be a JSON object");

            foreach (var field in Properties(filePath, $"profiles.{profileName}", profileProp.Value))
            {
                var key = $"profiles.{profileName}.{field.Name}";
                switch (field.Name.ToLowerInvariant())
                {
                    case "modelid":
                    case "reasoningeffort":
                    case "promptvariant":
                    case "apikey":
                        CheckValueKind(filePath, key, field.Value, JsonValueKind.String);

                        break;
                    case "editformat":
                        CheckValueKind(filePath, key, field.Value, JsonValueKind.String);
                        var editFormat = ReadString(filePath, key, field.Value);

                        if (editFormat != EditFormats.SearchReplace) throw new SettingsValidationException(filePath, key, $"'{editFormat}' is not supported; editFormat must be '{EditFormats.SearchReplace}'");

                        break;
                    case "protocol":
                        CheckValueKind(filePath, key, field.Value, JsonValueKind.String);
                        var protocol = ReadString(filePath, key, field.Value);

                        // Blank means chat-completions (ProtocolClientSupport.ProtocolOf); any other value is one of the
                        // list as written, apart from case.
                        if (!string.IsNullOrWhiteSpace(protocol) &&
                            !Profile.Protocols.Contains(protocol, StringComparer.OrdinalIgnoreCase))
                            throw new SettingsValidationException(filePath, key,
                                $"'{protocol}' is not supported; protocol must be {QuotedChoices(Profile.Protocols)}");

                        break;
                    case "provider":
                        CheckValueKind(filePath, key, field.Value, JsonValueKind.Object);
                        ValidateProviderDetails(filePath, key, field.Value);

                        break;
                    case "sampling":
                        CheckValueKind(filePath, key, field.Value, JsonValueKind.Object);
                        ValidateSamplingDetails(filePath, key, field.Value);

                        break;
                    case "extras":
                        CheckValueKind(filePath, key, field.Value, JsonValueKind.Object);
                        CheckExtrasText(filePath, key, field.Value);

                        break;
                    case "contextwindow":
                        if (field.Value.ValueKind != JsonValueKind.Number ||
                            !field.Value.TryGetInt32(out var contextWindow) ||
                            contextWindow <= 0)
                            throw new SettingsValidationException(filePath, key, $"Expected a positive integer (tokens) for key '{key}'");

                        break;
                    case "looplimit":
                        if (field.Value.ValueKind != JsonValueKind.Number ||
                            !field.Value.TryGetInt32(out var loopLimit) ||
                            loopLimit <= 0)
                            throw new SettingsValidationException(filePath, key, $"Expected a positive integer for key '{key}'");

                        break;
                    default:
                        throw new SettingsValidationException(filePath, key, $"Unknown key '{field.Name}'");
                }
            }

            ValidateProviderAuth(filePath, profileName, profileProp.Value);
        }
    }

    private static void ValidateProviderDetails(string filePath, string parentKey, JsonElement element)
    {
        foreach (var prop in Properties(filePath, parentKey, element))
        {
            var key = $"{parentKey}.{prop.Name}";
            switch (prop.Name.ToLowerInvariant())
            {
                case "endpoint":
                case "apikey":
                    CheckValueKind(filePath, key, prop.Value, JsonValueKind.String);

                    break;
                case "auth":
                    CheckValueKind(filePath, key, prop.Value, JsonValueKind.String);
                    var auth = ReadString(filePath, key, prop.Value);

                    if (auth != ProviderSettings.ChatGptAuth)
                        throw new SettingsValidationException(filePath, key,
                            $"'{auth}' is not supported; auth must be '{ProviderSettings.ChatGptAuth}'");

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{prop.Name}'");
            }
        }
    }

    /// <summary>
    ///     The rules of <c>provider.auth</c> that span a profile, checked once its fields are valid: the ChatGPT sign-in
    ///     needs <c>protocol: "responses"</c> and replaces the API key, so the profile sets neither <c>apiKey</c> nor
    ///     <c>provider.apiKey</c>. A wrong combination fails here, at load, and not in the middle of a turn. Like the
    ///     deserializer, the last of several same-named keys is the one that counts.
    /// </summary>
    private static void ValidateProviderAuth(string filePath, string profileName, JsonElement profile)
    {
        JsonElement? provider = null;
        string? protocol = null;
        var profileApiKey = false;
        var providerName = "provider";
        foreach (var field in profile.EnumerateObject())
            switch (field.Name.ToLowerInvariant())
            {
                case "provider":
                    provider = field.Value;
                    providerName = field.Name;

                    break;
                case "protocol":
                    protocol = ReadString(filePath, $"profiles.{profileName}.{field.Name}", field.Value);

                    break;
                case "apikey":
                    profileApiKey = true;

                    break;
            }

        if (provider is not { } providerElement) return;

        string? authName = null;
        var providerApiKey = false;
        foreach (var prop in providerElement.EnumerateObject())
            switch (prop.Name.ToLowerInvariant())
            {
                case "auth":
                    authName = prop.Name;

                    break;
                case "apikey":
                    providerApiKey = true;

                    break;
            }

        if (authName is null) return;

        var key = $"profiles.{profileName}.{providerName}.{authName}";

        if (!string.Equals(protocol, Profile.ResponsesProtocol, StringComparison.OrdinalIgnoreCase))
            throw new SettingsValidationException(filePath, key,
                $"auth '{ProviderSettings.ChatGptAuth}' needs protocol '{Profile.ResponsesProtocol}' in the same profile");

        if (profileApiKey || providerApiKey)
            throw new SettingsValidationException(filePath, key,
                $"auth '{ProviderSettings.ChatGptAuth}' replaces the API key; remove '{(providerApiKey ? "provider.apiKey" : "apiKey")}' from the profile");
    }

    private static void ValidateSamplingDetails(string filePath, string parentKey, JsonElement element)
    {
        foreach (var prop in Properties(filePath, parentKey, element))
        {
            var key = $"{parentKey}.{prop.Name}";
            switch (prop.Name.ToLowerInvariant())
            {
                case "temperature":
                case "topp":
                case "topk":
                    CheckValueKind(filePath, key, prop.Value, JsonValueKind.Number);

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{prop.Name}'");
            }
        }
    }

    private static void ValidateProvidersObject(string filePath, JsonElement providersElement)
    {
        foreach (var property in Properties(filePath, "providers", providersElement))
        {
            var key = $"providers.{property.Name}";
            switch (property.Name.ToLowerInvariant())
            {
                case "maxrepairs":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var maxRepairs) ||
                        maxRepairs < 0)
                        throw new SettingsValidationException(filePath, key, $"Expected a non-negative integer for key '{key}'");

                    break;
                default:
                    throw new SettingsValidationException(filePath, key, $"Unknown key '{property.Name}'");
            }
        }
    }

    private static void CheckBooleanValue(string filePath, string key, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.True && value.ValueKind != JsonValueKind.False) throw new SettingsValidationException(filePath, key, $"Expected boolean value for key '{key}'");
    }

    private static void CheckValueKind(string filePath, string key, JsonElement value, JsonValueKind expectedKind)
    {
        if (value.ValueKind != expectedKind) throw new SettingsValidationException(filePath, key, $"Expected {expectedKind} value for key '{key}', got {value.ValueKind}");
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
                throw new SettingsValidationException(filePath, key,
                    "A key name in this object contains an unpaired UTF-16 surrogate escape");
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
                    CheckExtrasText(filePath, $"{key}.{property.Name}", property.Value);

                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                    CheckExtrasText(filePath, $"{key}[{index++}]", item);

                break;
            case JsonValueKind.String:
                ReadString(filePath, key, element);

                break;
        }
    }

    /// <summary>
    ///     Merges high-precedence settings over low-precedence settings according to AD-13.
    ///     Objects merge key by key, lists replace, and a profile replaces as a whole by name. Profile names match
    ///     case-insensitively, and the merged name takes the higher tier's spelling.
    /// </summary>
    public static Settings MergeSettings(Settings lower, Settings higher)
    {
        // 1. defaultProfile: higher wins if non-null
        var defaultProfile = higher.DefaultProfile ?? lower.DefaultProfile;

        // 2. Profiles: a profile replaces as a whole by name (AD-13)
        var profiles = MergeProfiles(lower.Profiles, higher.Profiles);

        // 3. Providers: object merge (a non-null higher value wins)
        var providers = MergeProviders(lower.Providers, higher.Providers);

        // 4. Tools: object merge
        var tools = MergeTools(lower.Tools, higher.Tools);

        // 5. Hooks: concatenate in precedence order (higher first, then lower)
        var hooks = MergeHooksInternal(lower.Hooks, higher.Hooks);

        // 6. Jev: object merge
        var jev = MergeJev(lower.Jev, higher.Jev);

        // 7. Mcp: object merge
        var mcp = MergeMcp(lower.Mcp, higher.Mcp);

        // 8. CodeIntel: object merge
        var codeIntel = MergeCodeIntel(lower.CodeIntel, higher.CodeIntel);

        // 9. Search: object merge
        var search = MergeSearch(lower.Search, higher.Search);

        // 10. Claude: object merge
        var claude = MergeClaude(lower.Claude, higher.Claude);

        // 11. Context: object merge
        var context = MergeContext(lower.Context, higher.Context);

        // 12. Handoff: object merge (testCommands is a list, so a higher layer's replaces the lower one)
        var handoff = MergeHandoff(lower.Handoff, higher.Handoff);

        // 13. Agents: runners merge entry by entry, names matched ordinally, a higher layer's entry winning
        var agents = MergeAgents(lower.Agents, higher.Agents);

        return new Settings(
            defaultProfile,
            profiles,
            providers,
            tools,
            hooks,
            jev,
            mcp,
            codeIntel,
            search,
            claude,
            context,
            handoff,
            agents
        );
    }

    private static Dictionary<string, Profile>? MergeProfiles(Dictionary<string, Profile>? lower, Dictionary<string, Profile>? higher)
    {
        if (lower == null && higher == null) return null;
        var result = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase);

        if (lower != null)
            foreach (var kvp in lower)
                result[kvp.Key] = kvp.Value;

        if (higher != null)
            foreach (var kvp in higher)
            {
                // Profile replaces as a whole by name (AD-13). Names match case-insensitively, and the higher tier's
                // spelling wins: the indexer alone would replace the value but keep the lower tier's key, so the
                // existing entry is removed first.
                result.Remove(kvp.Key);
                result[kvp.Key] = kvp.Value;
            }

        return result;
    }

    private static Dictionary<string, T>? MergeDictionary<T>(Dictionary<string, T>? lower, Dictionary<string, T>? higher)
    {
        if (lower == null && higher == null) return null;
        var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);

        if (lower != null)
            foreach (var kvp in lower)
                result[kvp.Key] = kvp.Value;

        if (higher != null)
            foreach (var kvp in higher)
                result[kvp.Key] = kvp.Value;

        return result;
    }

    private static ProvidersSettings? MergeProviders(ProvidersSettings? lower, ProvidersSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new ProvidersSettings(higher.MaxRepairs ?? lower.MaxRepairs);
    }

    private static ToolSettings? MergeTools(ToolSettings? lower, ToolSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new ToolSettings(
            higher.MaxResultChars != 0 ? higher.MaxResultChars : lower.MaxResultChars,
            higher.MaxIterations != 0 ? higher.MaxIterations : lower.MaxIterations,
            higher.TimeoutSeconds != 0 ? higher.TimeoutSeconds : lower.TimeoutSeconds,
            MergeBashTool(lower.Bash, higher.Bash),
            higher.Shell ?? lower.Shell,
            MergePowerShellTool(lower.PowerShell, higher.PowerShell));
    }

    private static BashToolSettings? MergeBashTool(BashToolSettings? lower, BashToolSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new BashToolSettings(
            higher.Timeout ?? lower.Timeout,
            higher.ReadOnlyPrefixes ?? lower.ReadOnlyPrefixes);
    }

    private static PowerShellToolSettings? MergePowerShellTool(PowerShellToolSettings? lower, PowerShellToolSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new PowerShellToolSettings(
            higher.Timeout ?? lower.Timeout,
            higher.ReadOnlyPrefixes ?? lower.ReadOnlyPrefixes);
    }

    private static SearchSettings? MergeSearch(SearchSettings? lower, SearchSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new SearchSettings(
            higher.RespectIgnore ?? lower.RespectIgnore,
            UnionPatterns(lower.SensitiveFiles, higher.SensitiveFiles)
        );
    }

    /// <summary>
    ///     <c>search.sensitiveFiles</c> is the exception to list replacement: layers merge by ordinal union, the lower
    ///     layer's patterns first and duplicates dropped, so no layer can remove a lower layer's pattern (NFR16).
    /// </summary>
    private static IReadOnlyList<string>? UnionPatterns(IReadOnlyList<string>? lower, IReadOnlyList<string>? higher)
    {
        if (lower == null && higher == null) return null;

        return (lower ?? []).Concat(higher ?? []).Distinct(StringComparer.Ordinal).ToList();
    }

    private static ClaudeSettings? MergeClaude(ClaudeSettings? lower, ClaudeSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new ClaudeSettings(
            higher.Hooks ?? lower.Hooks,
            higher.Skills ?? lower.Skills,
            higher.Agents ?? lower.Agents
        );
    }

    private static ContextSettings? MergeContext(ContextSettings? lower, ContextSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new ContextSettings(
            higher.WarnPercent ?? lower.WarnPercent,
            higher.HandoffPercent ?? lower.HandoffPercent,
            higher.MaxHandoffs ?? lower.MaxHandoffs);
    }

    private static HandoffSettings? MergeHandoff(HandoffSettings? lower, HandoffSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new HandoffSettings(higher.TestCommands ?? lower.TestCommands);
    }

    private static AgentsSettings? MergeAgents(AgentsSettings? lower, AgentsSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;
        if (lower.Runners == null || higher.Runners == null) return new AgentsSettings(higher.Runners ?? lower.Runners);

        var runners = new Dictionary<string, string>(lower.Runners, StringComparer.Ordinal);
        foreach (var (name, runner) in higher.Runners) runners[name] = runner;

        return new AgentsSettings(runners);
    }

    private static CodeIntelSettings? MergeCodeIntel(CodeIntelSettings? lower, CodeIntelSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new CodeIntelSettings(
            higher.RepoMapTokens ?? lower.RepoMapTokens
        );
    }

    private static JevSettings? MergeJev(JevSettings? lower, JevSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new JevSettings(
            Enabled: higher.Enabled ?? lower.Enabled,
            Timeout: higher.Timeout ?? lower.Timeout,
            Preview: higher.Preview ?? lower.Preview,
            Model: higher.Model ?? lower.Model,
            ApiKey: higher.ApiKey ?? lower.ApiKey,
            Search: MergeJevGroup(lower.Search, higher.Search,
                (l, h) => new JevSearchSettings(MergeJevPoint(l.Rerank, h.Rerank))),
            Subagent: MergeJevGroup(lower.Subagent, higher.Subagent,
                (l, h) => new JevSubagentSettings(MergeJevPoint(l.Route, h.Route))),
            Skill: MergeJevGroup(lower.Skill, higher.Skill,
                (l, h) => new JevSkillSettings(MergeJevPoint(l.Hint, h.Hint))),
            Hook: MergeJevGroup(lower.Hook, higher.Hook,
                (l, h) => new JevHookSettings(MergeJevPoint(l.AskBrake, h.AskBrake)))
        );
    }

    private static T? MergeJevGroup<T>(T? lower, T? higher, Func<T, T, T> merge) where T : class
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return merge(lower, higher);
    }

    private static JevDecisionPointSettings? MergeJevPoint(JevDecisionPointSettings? lower, JevDecisionPointSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new JevDecisionPointSettings(
            higher.Threshold ?? lower.Threshold,
            higher.Enabled ?? lower.Enabled);
    }

    private static McpSettings? MergeMcp(McpSettings? lower, McpSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;
        var servers = MergeDictionary(lower.Servers, higher.Servers);

        return new McpSettings(servers, higher.ConnectTimeout ?? lower.ConnectTimeout);
    }

    private static HookSettings? MergeHooksInternal(HookSettings? lower, HookSettings? higher)
    {
        if (lower == null) return higher;
        if (higher == null) return lower;

        return new HookSettings(
            !string.IsNullOrEmpty(higher.AskDefault) ? higher.AskDefault : lower.AskDefault,
            higher.MaxStopContinuations ?? lower.MaxStopContinuations,
            ConcatHookLists(higher.SessionStart, lower.SessionStart),
            ConcatHookLists(higher.UserPromptSubmit, lower.UserPromptSubmit),
            ConcatHookLists(higher.PreToolUse, lower.PreToolUse),
            ConcatHookLists(higher.PostToolUse, lower.PostToolUse),
            ConcatHookLists(higher.Stop, lower.Stop),
            ConcatHookLists(higher.SubagentStop, lower.SubagentStop)
        );
    }

    private static List<HookMatcherEntry>? ConcatHookLists(List<HookMatcherEntry>? higher, List<HookMatcherEntry>? lower)
    {
        if (higher == null && lower == null) return null;
        var list = new List<HookMatcherEntry>();
        if (higher != null) list.AddRange(higher);
        if (lower != null) list.AddRange(lower);

        return list;
    }

    public static HookSettings? LoadClaudeHooks(
        string claudeSettingsPath,
        TextWriter? stderr = null,
        IHookDiagnostics? diagnostics = null)
    {
        if (!File.Exists(claudeSettingsPath)) return null;

        try
        {
            var json = File.ReadAllText(claudeSettingsPath);
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Root element must be a JSON object.");

            foreach (var prop in doc.RootElement.EnumerateObject())
                if (string.Equals(prop.Name, "hooks", StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) throw new JsonException("Property 'hooks' must be a JSON object.");

                    var hooks = JsonSerializer.Deserialize<HookSettings>(prop.Value.GetRawText(), JsonOptions);

                    if (hooks != null) return hooks with { AskDefault = null, MaxStopContinuations = null };
                }
        }
        catch (Exception ex)
        {
            try
            {
                var fullPath = Path.GetFullPath(claudeSettingsPath);
                var err = stderr ?? Console.Error;
                err.WriteLine($"Warning: Failed to parse Claude settings file '{DisplayText.Safe(claudeSettingsPath)}' (key 'hooks'): {DisplayText.Safe(ex.Message)}");
                diagnostics?.Write("hook", new
                {
                    file = DisplayText.Safe(fullPath),
                    key = "hooks",
                    error = DisplayText.Safe(ex.Message)
                });
            }
            catch
            {
                // Defensive: logging failures must never break non-fatal loading
            }
        }

        return null;
    }

    private static Settings MergeHooks(Settings settings, HookSettings claudeHooks)
    {
        var mergedHooks = MergeHooksInternal(settings.Hooks, claudeHooks);

        return settings with { Hooks = mergedHooks };
    }
}
