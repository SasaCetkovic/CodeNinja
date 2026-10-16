using System.Collections.Frozen;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Config;

/// <summary>A settings file as one read gave it: its validated settings, its text and its root element.</summary>
/// <param name="Raw">The root object; the default element when the reader did not keep it.</param>
public sealed record SettingsFile(Settings Settings, string Text, JsonElement Raw);

/// <summary>
///     The MCP settings with the project's <c>.mcp.json</c> applied (see <see cref="SettingsLoader.ApplyProjectMcpFile" />),
///     the names of the file's valid servers, and the names it skips for an unknown key.
/// </summary>
internal sealed record ProjectMcpSettings(McpSettings? Mcp, IReadOnlySet<string> Native, IReadOnlySet<string> Skipped);

/// <summary>
///     Loads and merges layered settings files with XDG path resolution, strict validation, and AD-13 merge rules.
/// </summary>
public static class SettingsLoader
{
    /// <summary>The <c>diagnostics</c> kind of an ignored project settings key.</summary>
    private const string _SettingsWarningKind = "settings-warning";

    /// <summary>The <c>reason</c> of a <see cref="_SettingsWarningKind" /> record for a key only user settings may set.</summary>
    private const string _UserSettingsOnlyReason = "user-settings-only";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = SettingsJsonContext.Resolver
    };

    private static readonly FrozenSet<string> _mcpServerKeys = new[]
    {
        "command", "url", "type", "access", "args", "env", "headers", "readOnlyHint", "tools"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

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
        {
            projectSettings = WithProjectJevBraked(projectSettings, projectConfigPath, userConfigPath,
                ref jevHintShown, stderr, diagnostics);
        }

        if (localSettings != null)
        {
            localSettings = WithProjectJevBraked(
                localSettings,
                localConfigPath,
                userConfigPath,
                ref jevHintShown,
                stderr,
                diagnostics);
        }

        // Determine effective claude.hooks toggle across CodeNinja tiers & CLI
        var claudeHooksEnabled = settings.Claude?.Hooks ?? true;
        if (userSettings?.Claude?.Hooks != null)
        {
            claudeHooksEnabled = userSettings.Claude.Hooks.Value;
        }

        if (projectSettings?.Claude?.Hooks != null)
        {
            claudeHooksEnabled = projectSettings.Claude.Hooks.Value;
        }

        if (localSettings?.Claude?.Hooks != null)
        {
            claudeHooksEnabled = localSettings.Claude.Hooks.Value;
        }

        if (cliOverrides?.Claude?.Hooks != null)
        {
            claudeHooksEnabled = cliOverrides.Claude.Hooks.Value;
        }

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
            if (userClaudeHooks != null)
            {
                current = MergeHooks(current, userClaudeHooks);
            }
        }

        // Tier 5: User XDG ($XDG_CONFIG_HOME/codeninja/settings.json)
        if (userSettings != null)
        {
            current = MergeSettings(current, userSettings);
        }

        // Tier 4: Project Claude (.claude/settings.json)
        if (claudeHooksEnabled && File.Exists(projectClaudePath))
        {
            var projectClaudeHooks = LoadClaudeHooks(projectClaudePath, stderr, diagnostics);
            if (projectClaudeHooks != null)
            {
                current = MergeHooks(current, projectClaudeHooks);
            }
        }

        // Tier 3: Project (.codeninja/settings.json)
        if (projectSettings != null)
        {
            current = MergeSettings(current, projectSettings);
        }

        // Tier 2: Project local Claude (.claude/settings.local.json)
        if (claudeHooksEnabled && File.Exists(localClaudePath))
        {
            var localClaudeHooks = LoadClaudeHooks(localClaudePath, stderr, diagnostics);
            if (localClaudeHooks != null)
            {
                current = MergeHooks(current, localClaudeHooks);
            }
        }

        // Tier 1: Project local (.codeninja/settings.local.json)
        if (localSettings != null)
        {
            current = MergeSettings(current, localSettings);
        }

        // Tier 0: CLI flags on top
        if (cliOverrides != null)
        {
            current = MergeSettings(current, cliOverrides);
        }

        var (mcp, _, _) = ApplyProjectMcpFile(current.Mcp, projectRoot, stderr, diagnostics);
        if (!ReferenceEquals(mcp, current.Mcp))
        {
            current = current with { Mcp = mcp };
        }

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
    internal static ProjectMcpSettings ApplyProjectMcpFile(
        McpSettings? mcp,
        string projectRoot,
        TextWriter? stderr,
        IHookDiagnostics? diagnostics)
    {
        var mcpPath = Path.Combine(projectRoot, ".mcp.json");
        if (!File.Exists(mcpPath))
        {
            var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            return new ProjectMcpSettings(mcp, none, none);
        }

        var (native, skipped) = LoadProjectMcpFileCore(mcpPath, stderr, diagnostics);
        var names = new HashSet<string>(native.Servers?.Keys ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        return new ProjectMcpSettings(MergeMcp(RemoveMcpServers(mcp, skipped), native), names, skipped);
    }

    /// <summary>
    ///     The brake-only rule for a project layer (<c>.codeninja/settings.json</c> or <c>.codeninja/settings.local.json</c>):
    ///     removes <c>jev.enabled: true</c>, every <c>jev.&lt;point&gt;.enabled: true</c> and a non-empty <c>jev.apiKey</c>,
    ///     so only user settings and the built-in defaults can turn Jev or a point on or supply the key. Each file is
    ///     normalized by presence, so a set value here means this file set it. Each removed key gets one stderr warning and one
    ///     <see cref="_SettingsWarningKind" /> record, in the order <c>jev.enabled</c>, <c>jev.apiKey</c>, then the points; the
    ///     first ignored <c>jev.enabled: true</c> of a load also prints a hint naming the user settings file. Disabling values
    ///     (<c>false</c>, <c>"apiKey": ""</c>) pass through. The key's value is never shown.
    /// </summary>
    internal static Settings WithProjectJevBraked(
        Settings settings,
        string filePath,
        string userConfigPath,
        ref bool hintShown,
        TextWriter? stderr,
        IHookDiagnostics? diagnostics)
    {
        var jev = settings.Jev;

        if (jev == null)
        {
            return settings;
        }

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

    private static void WarnIgnoredJevKey(
        string filePath,
        string key,
        string action,
        TextWriter? stderr,
        IHookDiagnostics? diagnostics)
    {
        var file = DisplayText.Safe(filePath);
        WriteDisplayLine(stderr, $"warning: ignoring '{key}' in '{file}': only user settings can {action}");
        try
        {
            diagnostics?.Write(_SettingsWarningKind, new { file, key, reason = _UserSettingsOnlyReason });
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

    /// <summary>A loaded <c>.mcp.json</c>: its valid servers, and the names of the servers it skips for an unknown key.</summary>
    private sealed record NativeMcpFile(McpSettings Settings, HashSet<string> Skipped);

    /// <summary>
    ///     Loads native <c>.mcp.json</c>. Syntax and type errors are strict, as are server names in one
    ///     <c>mcpServers</c> object that differ only in letter case; a server definition with a key CodeNinja does
    ///     not understand (e.g. written for another tool) is skipped with a warning. Also returns the names of the servers
    ///     skipped for an unknown key (excluding names later redefined validly in the same document).
    /// </summary>
    private static NativeMcpFile LoadProjectMcpFileCore(string filePath, TextWriter? stderr, IHookDiagnostics? diagnostics)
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
                {
                    if (!spellings.TryAdd(server.Name, server.Name) && spellings[server.Name] != server.Name)
                    {
                        var name = DisplayText.Safe(server.Name);

                        throw new SettingsValidationException(filePath, $"mcpServers.{name}",
                            $"Server name '{name}' differs only in letter case from '{DisplayText.Safe(spellings[server.Name])}'");
                    }
                }

                foreach (var server in Properties(filePath, "mcpServers", property.Value))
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

                        diagnostics?.Write("mcp", new { server = name, reason = "unknown-key", key = field, file });
                        servers.Remove(server.Name);
                        skipped.Add(server.Name);

                        continue;
                    }

                    ValidateObject(filePath, key, server.Value, _mcpServerRules, true);
                    McpServerSettings definition;
                    try
                    {
                        definition = server.Value.Deserialize<McpServerSettings>(_jsonOptions)!;
                    }
                    catch (JsonException ex)
                    {
                        throw new SettingsValidationException(filePath, key, ex.Message);
                    }

                    servers[server.Name] = definition;
                    skipped.Remove(server.Name);
                }
            }

            return new NativeMcpFile(new McpSettings(servers), skipped);
        }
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
        foreach (var kvp in mcp.Servers)
        {
            if (!remove.Contains(kvp.Key))
            {
                servers[kvp.Key] = kvp.Value;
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
        var xdgConfigHome = !string.IsNullOrWhiteSpace(xdgConfigHomeOverride) ? xdgConfigHomeOverride
            : string.IsNullOrWhiteSpace(userHomeOverride) ? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")
            : null;

        if (!string.IsNullOrWhiteSpace(xdgConfigHome) && Path.IsPathFullyQualified(xdgConfigHome))
        {
            return Path.Combine(xdgConfigHome, "codeninja", "settings.json");
        }

        var home = userHomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.Combine(home, ".config", "codeninja", "settings.json");
    }

    /// <summary>
    ///     Loads a settings file and strictly validates that it contains no unknown keys or invalid value types.
    /// </summary>
    public static Settings LoadAndValidateSettingsFile(string filePath)
    {
        return ReadSettingsFile(filePath, false).Settings;
    }

    /// <summary>
    ///     Reads a settings file once and validates it as <see cref="LoadAndValidateSettingsFile" /> does, keeping the text
    ///     and the root element that were validated, so a change can apply to exactly that text (A13).
    /// </summary>
    /// <exception cref="SettingsValidationException">The file is not valid settings.</exception>
    public static SettingsFile LoadSettingsFile(string filePath)
    {
        return ReadSettingsFile(filePath, true);
    }

    private static SettingsFile ReadSettingsFile(string filePath, bool keepRaw)
    {
        var jsonText = File.ReadAllText(filePath);

        // One UTF-8 copy serves both the validating parse and the deserializer, so the deserializer's error positions
        // stay those of the whole text.
        var utf8 = Encoding.UTF8.GetBytes(jsonText);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8);
        }
        catch (JsonException ex)
        {
            throw new SettingsValidationException(filePath, "syntax", ex.Message);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new SettingsValidationException(filePath, "root", "Root must be a JSON object");
            }

            ValidateObject(filePath, null, doc.RootElement, _rootRules);

            Settings settings;
            try
            {
                settings = JsonSerializer.Deserialize<Settings>(utf8, _jsonOptions) ?? new Settings();
            }
            catch (JsonException ex)
            {
                var key = ex.Path ?? "unknown";

                throw new SettingsValidationException(filePath, key, ex.Message);
            }

            return new SettingsFile(WithUnsetKeysNormalized(settings, doc.RootElement), jsonText,
                keepRaw ? doc.RootElement.Clone() : default);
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
            settings = settings with
            {
                Hooks = hooks with
                {
                    AskDefault = hookKeys.Contains("askDefault") ? hooks.AskDefault : null,
                    MaxStopContinuations = hookKeys.Contains("maxStopContinuations") ? hooks.MaxStopContinuations : null
                }
            };
        }

        if (settings.Claude is { } claude && PresentKeys(root, "claude") is { } claudeKeys)
        {
            settings = settings with
            {
                Claude = new ClaudeSettings(
                    claudeKeys.Contains("hooks") ? claude.Hooks : null,
                    claudeKeys.Contains("skills") ? claude.Skills : null,
                    claudeKeys.Contains("agents") ? claude.Agents : null)
            };
        }

        if (settings.Jev is { } jev && PresentKeys(root, "jev") is { } jevKeys)
        {
            settings = settings with
            {
                Jev = jev with
                {
                    Timeout = jevKeys.Contains("timeout") ? jev.Timeout : null,
                    Preview = jevKeys.Contains("preview") ? jev.Preview : null,
                    Model = jevKeys.Contains("model") ? jev.Model : null,
                    ApiKey = jevKeys.Contains("apiKey") ? jev.ApiKey : null
                }
            };
        }

        if (settings.Search is { } search && PresentKeys(root, "search", true) is { } searchKeys)
        {
            settings = settings with
            {
                Search = search with { RespectIgnore = searchKeys.Contains("respectIgnore") ? search.RespectIgnore : null }
            };
        }

        if (settings.CodeIntel is { } codeIntel && PresentKeys(root, "codeIntel", true) is { } codeIntelKeys)
        {
            settings = settings with
            {
                CodeIntel = new CodeIntelSettings(codeIntelKeys.Contains("repoMapTokens") ? codeIntel.RepoMapTokens : null)
            };
        }

        return settings;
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
            if (string.Equals(property.Name, section, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Object)
            {
                if (present is null || lastOnly)
                {
                    present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                foreach (var key in property.Value.EnumerateObject())
                {
                    present.Add(key.Name);
                }
            }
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
        ["timeout"] = PositiveInt(" (seconds)"),
        ["readonlyprefixes"] = _nonEmptyStrings
    });

    private static readonly FrozenDictionary<string, Rule> _toolsRules = Rules(new()
    {
        ["maxresultchars"] = PositiveInt(""),
        ["maxiterations"] = _numberValue,
        ["timeoutseconds"] = _numberValue,
        ["bash"] = Object(_shellToolRules),
        ["powershell"] = Object(_shellToolRules),
        ["shell"] = (f, k, v) =>
        {
            if (v.ValueKind != JsonValueKind.String || ReadString(f, k, v) is not (Shells.Bash or Shells.PowerShell))
            {
                throw new SettingsValidationException(f, k, $"Expected '{Shells.Bash}' or '{Shells.PowerShell}' for key '{k}'");
            }
        }
    });

    private static readonly FrozenDictionary<string, Rule> _searchRules = Rules(new()
    {
        ["respectignore"] = _booleanValue,
        ["sensitivefiles"] = (f, k, v) =>
        {
            _nonEmptyStrings(f, k, v);

            if (v.EnumerateArray().Any(item => item.GetString()!.StartsWith('!')))
            {
                throw new SettingsValidationException(f, k, $"A pattern in '{k}' starts with '!'; patterns can only be added, never removed");
            }
        }
    });

    private static readonly FrozenDictionary<string, Rule> _claudeRules = Rules(new()
    {
        ["hooks"] = _booleanValue,
        ["skills"] = _booleanValue,
        ["agents"] = _booleanValue
    });

    private static readonly FrozenDictionary<string, Rule> _contextRules = Rules(new()
    {
        ["warnpercent"] = IntRange(1, 100),
        ["handoffpercent"] = IntRange(1, 100),
        ["maxhandoffs"] = IntRange(0, 100)
    });

    private static readonly FrozenDictionary<string, Rule> _handoffRules = Rules(new() { ["testcommands"] = _nonEmptyStrings });

    /// <summary>
    ///     <c>agents.runners</c>: an object whose values are each one of <see cref="AgentsSettings.RunnerValues" />, matched
    ///     exactly; an entry's key is <c>agents.runners.&lt;name&gt;</c>. Names are not checked here, since agent types are
    ///     discovered later.
    /// </summary>
    private static readonly FrozenDictionary<string, Rule> _agentsRules = Rules(new()
    {
        ["runners"] = (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Object);
            foreach (var entry in Properties(f, k, v))
            {
                var entryKey = $"{k}.{entry.Name}";
                if (entry.Value.ValueKind != JsonValueKind.String ||
                    !AgentsSettings.RunnerValues.Contains(ReadString(f, entryKey, entry.Value)))
                {
                    throw new SettingsValidationException(f, entryKey,
                        $"Expected {QuotedChoices(AgentsSettings.RunnerValues)} for key '{entryKey}'");
                }
            }
        }
    });

    private static readonly FrozenDictionary<string, Rule> _codeIntelRules = Rules(new() { ["repomaptokens"] = _numberValue });

    private static readonly FrozenDictionary<string, Rule> _jevPointRules = Rules(new()
    {
        ["threshold"] = (f, k, v) =>
        {
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var threshold) ||
                double.IsNaN(threshold) || threshold < 0 || threshold > 1)
            {
                throw new SettingsValidationException(f, k, $"Expected a number in [0, 1] for key '{k}'");
            }
        },
        ["enabled"] = _booleanValue
    });

    private static readonly Rule _jevPoint = Object(_jevPointRules);

    private static readonly FrozenDictionary<string, Rule> _jevRules = Rules(new()
    {
        ["timeout"] = PositiveInt(" (seconds)"),
        ["enabled"] = _booleanValue,
        ["preview"] = _booleanValue,
        ["model"] = _stringValue,
        ["apikey"] = _stringValue,
        ["search"] = JevGroup("rerank"),
        ["subagent"] = JevGroup("route"),
        ["skill"] = JevGroup("hint"),
        ["hook"] = JevGroup("askBrake")
    });

    private static readonly FrozenDictionary<string, Rule> _mcpToolsRules = Rules(new()
    {
        ["allow"] = _stringArray,
        ["deny"] = _stringArray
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
        ["command"] = _stringValue,
        ["url"] = _stringValue,
        ["type"] = _stringValue,
        ["access"] = _stringValue,
        ["args"] = _stringArray,
        ["env"] = _mcpNamedStrings,
        ["headers"] = _mcpNamedStrings,
        ["readonlyhint"] = _booleanValue,
        ["tools"] = Object(_mcpToolsRules, true)
    });

    private static readonly Rule _mcpServer = Object(_mcpServerRules, true);

    private static readonly FrozenDictionary<string, Rule> _mcpRules = Rules(new()
    {
        ["connecttimeout"] = (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Number);

            if (!v.TryGetInt32(out var timeout) || timeout <= 0)
            {
                throw new SettingsValidationException(f, k, "Must be a positive integer number of seconds");
            }
        },
        ["servers"] = (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Object);

            // Case-only name clashes within one servers object are rejected (as for .mcp.json): they would
            // otherwise survive as two servers or collapse into one depending on whether a lower layer has mcp.
            var spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var server in Properties(f, k, v))
            {
                if (!spellings.TryAdd(server.Name, server.Name) && spellings[server.Name] != server.Name)
                {
                    var name = DisplayText.Safe(server.Name);

                    throw new SettingsValidationException(f, $"{k}.{name}",
                        $"Server name '{name}' differs only in letter case from '{DisplayText.Safe(spellings[server.Name])}'");
                }

                _mcpServer(f, $"{k}.{DisplayText.Safe(server.Name)}", server.Value);
            }
        }
    });

    private static readonly FrozenDictionary<string, Rule> _lspServerRules = Rules(new()
    {
        ["command"] = (f, k, v) =>
        {
            if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(ReadString(f, k, v)))
            {
                throw new SettingsValidationException(f, k, $"Expected a non-empty string for key '{k}'");
            }
        },
        ["args"] = _stringArray
    });

    private static readonly Rule _lspServer = Object(_lspServerRules);

    /// <summary>
    ///     <c>lsp.servers</c>: an object keyed by one of <see cref="LspSettings.ServerIds" />, matched ignoring case, each
    ///     entry a complete server definition with a <c>command</c>.
    /// </summary>
    private static readonly FrozenDictionary<string, Rule> _lspRules = Rules(new()
    {
        ["timeout"] = PositiveInt(" (seconds)"),
        ["servers"] = (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Object);

            // Case-only id clashes within one servers object are rejected, as for mcp.servers.
            var spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var server in Properties(f, k, v))
            {
                var name = DisplayText.Safe(server.Name);
                var serverKey = $"{k}.{name}";

                if (!LspSettings.ServerIds.Contains(server.Name, StringComparer.OrdinalIgnoreCase))
                {
                    throw new SettingsValidationException(f, serverKey,
                        $"Unknown language server '{name}'; expected {QuotedChoices(LspSettings.ServerIds)}");
                }

                if (!spellings.TryAdd(server.Name, server.Name) && spellings[server.Name] != server.Name)
                {
                    throw new SettingsValidationException(f, serverKey,
                        $"Server id '{name}' differs only in letter case from '{DisplayText.Safe(spellings[server.Name])}'");
                }

                _lspServer(f, serverKey, server.Value);

                if (!server.Value.EnumerateObject().Any(p => string.Equals(p.Name, "command", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new SettingsValidationException(f, $"{serverKey}.command", $"Missing required key '{serverKey}.command'");
                }
            }
        }
    });

    private static readonly FrozenDictionary<string, Rule> _hookCommandRules = Rules(new()
    {
        ["type"] = _stringValue,
        ["command"] = _stringValue,
        ["timeout"] = _numberValue
    });

    private static readonly FrozenDictionary<string, Rule> _hookMatcherRules = Rules(new()
    {
        ["matcher"] = _stringValue,
        ["hooks"] = Entries(_hookCommandRules)
    });

    private static readonly Rule _hookEvent = Entries(_hookMatcherRules);

    private static readonly FrozenDictionary<string, Rule> _hooksRules = Rules(new()
    {
        ["askdefault"] = (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.String);
            var askDefault = ReadString(f, k, v);

            if (!string.Equals(askDefault, "allow", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(askDefault, "deny", StringComparison.OrdinalIgnoreCase))
            {
                throw new SettingsValidationException(f, k, $"'{askDefault}' is not supported; askDefault must be 'allow' or 'deny'");
            }
        },
        ["maxstopcontinuations"] = (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Number);

            if (!v.TryGetInt32(out var maxStop) || maxStop < 0)
            {
                throw new SettingsValidationException(f, k, $"Expected a non-negative integer for key '{k}'");
            }
        },
        ["sessionstart"] = _hookEvent,
        ["userpromptsubmit"] = _hookEvent,
        ["pretooluse"] = _hookEvent,
        ["posttooluse"] = _hookEvent,
        ["stop"] = _hookEvent,
        ["subagentstop"] = _hookEvent
    });

    private static readonly FrozenDictionary<string, Rule> _providerRules = Rules(new()
    {
        ["endpoint"] = _stringValue,
        ["apikey"] = _stringValue,
        ["auth"] = (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.String);
            var auth = ReadString(f, k, v);

            if (auth != ProviderSettings.ChatGptAuth)
            {
                throw new SettingsValidationException(f, k, $"'{auth}' is not supported; auth must be '{ProviderSettings.ChatGptAuth}'");
            }
        }
    });

    private static readonly FrozenDictionary<string, Rule> _samplingRules = Rules(new()
    {
        ["temperature"] = _numberValue,
        ["topp"] = _numberValue,
        ["topk"] = _numberValue
    });

    private static readonly FrozenDictionary<string, Rule> _profileRules = Rules(new()
    {
        ["modelid"] = _stringValue,
        ["reasoningeffort"] = _stringValue,
        ["promptvariant"] = _stringValue,
        ["apikey"] = _stringValue,
        ["editformat"] = (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.String);
            var editFormat = ReadString(f, k, v);

            if (editFormat != EditFormats.SearchReplace)
            {
                throw new SettingsValidationException(f, k, $"'{editFormat}' is not supported; editFormat must be '{EditFormats.SearchReplace}'");
            }
        },
        ["protocol"] = (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.String);
            var protocol = ReadString(f, k, v);

            // Blank means chat-completions (ProtocolClientSupport.ProtocolOf); any other value is one of the list as
            // written, apart from case.
            if (!string.IsNullOrWhiteSpace(protocol) && !Profile.Protocols.Contains(protocol, StringComparer.OrdinalIgnoreCase))
            {
                throw new SettingsValidationException(f, k, $"'{protocol}' is not supported; protocol must be {QuotedChoices(Profile.Protocols)}");
            }
        },
        ["provider"] = Object(_providerRules),
        ["sampling"] = Object(_samplingRules),
        ["extras"] = (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Object);
            CheckExtrasText(f, k, v);
        },
        ["contextwindow"] = PositiveInt(" (tokens)"),
        ["looplimit"] = PositiveInt("")
    });

    private static readonly FrozenDictionary<string, Rule> _providersRules = Rules(new()
    {
        ["maxrepairs"] = (f, k, v) =>
        {
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var maxRepairs) || maxRepairs < 0)
            {
                throw new SettingsValidationException(f, k, $"Expected a non-negative integer for key '{k}'");
            }
        }
    });

    private static readonly FrozenDictionary<string, Rule> _rootRules = Rules(new()
    {
        ["defaultprofile"] = _stringValue,
        ["profiles"] = (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Object);
            ValidateProfilesObject(f, v);
        },
        ["providers"] = Section("providers", _providersRules),
        ["tools"] = Section("tools", _toolsRules),
        ["hooks"] = Section("hooks", _hooksRules),
        ["jev"] = Section("jev", _jevRules),
        ["mcp"] = Section("mcp", _mcpRules, true),
        ["codeintel"] = Section("codeIntel", _codeIntelRules),
        ["search"] = Section("search", _searchRules),
        ["claude"] = Section("claude", _claudeRules),
        ["context"] = Section("context", _contextRules),
        ["handoff"] = Section("handoff", _handoffRules),
        ["agents"] = Section("agents", _agentsRules),
        ["lsp"] = Section("lsp", _lspRules)
    });

    /// <summary>
    ///     Checks every key of the object <paramref name="element" /> against <paramref name="rules" />, in document order;
    ///     a key without a rule is unknown. <paramref name="parentKey" /> is null for the root, whose keys are their own path.
    ///     <paramref name="safeNames" /> shows key names through <see cref="DisplayText.Safe" /> in paths and messages.
    /// </summary>
    private static void ValidateObject(string filePath, string? parentKey, JsonElement element,
        FrozenDictionary<string, Rule> rules, bool safeNames = false)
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
    ///     A Jev point group (<c>jev.search</c>, ...): an object whose only key is <paramref name="point" />, matched
    ///     ignoring case, holding the point's settings.
    /// </summary>
    private static Rule JevGroup(string point)
    {
        return (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Object);
            foreach (var property in Properties(f, k, v))
            {
                var key = $"{k}.{property.Name}";

                if (!string.Equals(property.Name, point, StringComparison.OrdinalIgnoreCase))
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

            if (profileProp.Value.ValueKind != JsonValueKind.Object)
            {
                throw new SettingsValidationException(filePath, $"profiles.{profileName}", "Profile must be a JSON object");
            }

            ValidateObject(filePath, $"profiles.{profileName}", profileProp.Value, _profileRules);
            ValidateProviderAuth(filePath, profileName, profileProp.Value);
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
        {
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
        }

        if (provider is not { } providerElement)
        {
            return;
        }

        string? authName = null;
        var providerApiKey = false;
        foreach (var prop in providerElement.EnumerateObject())
        {
            switch (prop.Name.ToLowerInvariant())
            {
                case "auth":
                    authName = prop.Name;

                    break;
                case "apikey":
                    providerApiKey = true;

                    break;
            }
        }

        if (authName is null)
        {
            return;
        }

        var key = $"profiles.{profileName}.{providerName}.{authName}";

        if (!string.Equals(protocol, Profile.ResponsesProtocol, StringComparison.OrdinalIgnoreCase))
        {
            throw new SettingsValidationException(filePath, key,
                $"auth '{ProviderSettings.ChatGptAuth}' needs protocol '{Profile.ResponsesProtocol}' in the same profile");
        }

        if (profileApiKey || providerApiKey)
        {
            throw new SettingsValidationException(filePath, key,
                $"auth '{ProviderSettings.ChatGptAuth}' replaces the API key; remove '{(providerApiKey ? "provider.apiKey" : "apiKey")}' from the profile");
        }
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
    ///     Merges high-precedence settings over low-precedence settings according to AD-13.
    ///     Objects merge key by key, lists replace, and a profile replaces as a whole by name. Profile names match
    ///     case-insensitively, and the merged name takes the higher tier's spelling.
    /// </summary>
    public static Settings MergeSettings(Settings lower, Settings higher)
    {
        return new Settings(
            // defaultProfile: higher wins if non-null
            higher.DefaultProfile ?? lower.DefaultProfile,

            // Profiles: a profile replaces as a whole by name (AD-13)
            MergeProfiles(lower.Profiles, higher.Profiles),

            // Every other section is an object that merges key by key, a non-null higher value winning, except where noted.
            MergeObjects(lower.Providers, higher.Providers, (l, h) => new ProvidersSettings(h.MaxRepairs ?? l.MaxRepairs)),
            MergeObjects(lower.Tools, higher.Tools, (l, h) => new ToolSettings(
                Set(h.MaxResultChars) ?? l.MaxResultChars,
                Set(h.MaxIterations) ?? l.MaxIterations,
                Set(h.TimeoutSeconds) ?? l.TimeoutSeconds,
                MergeShellTool(l.Bash, h.Bash, (timeout, prefixes) => new BashToolSettings(timeout, prefixes)),
                h.Shell ?? l.Shell,
                MergeShellTool(l.PowerShell, h.PowerShell, (timeout, prefixes) => new PowerShellToolSettings(timeout, prefixes)))),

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

            // Agents: runners merge entry by entry, names matched ordinally, a higher layer's entry winning
            MergeObjects(lower.Agents, higher.Agents, (l, h) =>
            {
                if (l.Runners == null || h.Runners == null)
                {
                    return new AgentsSettings(h.Runners ?? l.Runners);
                }

                var runners = new Dictionary<string, string>(l.Runners, StringComparer.Ordinal);
                foreach (var (name, runner) in h.Runners)
                {
                    runners[name] = runner;
                }

                return new AgentsSettings(runners);
            }),

            // Lsp: a server entry replaces the lower entry for the same id (ids matched ignoring case), as for MCP servers
            MergeObjects(lower.Lsp, higher.Lsp, (l, h) => new LspSettings(MergeDictionary(l.Servers, h.Servers), h.Timeout ?? l.Timeout))
        );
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

    private static Dictionary<string, Profile>? MergeProfiles(Dictionary<string, Profile>? lower, Dictionary<string, Profile>? higher)
    {
        if (lower == null && higher == null)
        {
            return null;
        }

        var result = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase);

        if (lower != null)
        {
            foreach (var kvp in lower)
            {
                result[kvp.Key] = kvp.Value;
            }
        }

        if (higher != null)
        {
            foreach (var kvp in higher)
            {
                // Profile replaces as a whole by name (AD-13). Names match case-insensitively, and the higher tier's
                // spelling wins: the indexer alone would replace the value but keep the lower tier's key, so the
                // existing entry is removed first.
                result.Remove(kvp.Key);
                result[kvp.Key] = kvp.Value;
            }
        }

        return result;
    }

    private static Dictionary<string, T>? MergeDictionary<T>(Dictionary<string, T>? lower, Dictionary<string, T>? higher)
    {
        if (lower == null && higher == null)
        {
            return null;
        }

        var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);

        if (lower != null)
        {
            foreach (var kvp in lower)
            {
                result[kvp.Key] = kvp.Value;
            }
        }

        if (higher != null)
        {
            foreach (var kvp in higher)
            {
                result[kvp.Key] = kvp.Value;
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
    ///     <c>search.sensitiveFiles</c> is the exception to list replacement: layers merge by ordinal union, the lower
    ///     layer's patterns first and duplicates dropped, so no layer can remove a lower layer's pattern (NFR16).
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
            Hook: MergeObjects(l.Hook, h.Hook, (lg, hg) => new JevHookSettings(MergeJevPoint(lg.AskBrake, hg.AskBrake)))));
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

    private static HookSettings? LoadClaudeHooks(
        string claudeSettingsPath,
        TextWriter? stderr = null,
        IHookDiagnostics? diagnostics = null)
    {
        if (!File.Exists(claudeSettingsPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(claudeSettingsPath);
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Root element must be a JSON object.");
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "hooks", StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        throw new JsonException("Property 'hooks' must be a JSON object.");
                    }

                    var hooks = JsonSerializer.Deserialize<HookSettings>(prop.Value.GetRawText(), _jsonOptions);

                    if (hooks != null)
                    {
                        return hooks with { AskDefault = null, MaxStopContinuations = null };
                    }
                }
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
