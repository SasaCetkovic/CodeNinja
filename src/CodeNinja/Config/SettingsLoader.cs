using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Config;

public sealed record SettingsFile(Settings Settings, string Text, JsonElement Raw);

internal sealed record ProjectMcpSettings(
    McpSettings? Mcp,
    IReadOnlySet<string> Native,
    IReadOnlySet<string> Skipped,
    IReadOnlyList<McpUnknownKey> UnknownKeys);

internal sealed record McpUnknownKey(string Server, string Key, string File);

public sealed class SettingsLoader(ILogger<SettingsLoader> logger)
{
    private const string _UserSettingsOnlyReason = "user-settings-only";

    private static readonly FrozenSet<string> _mcpServerKeys = new[]
    {
        "command", "url", "type", "access", "args", "env", "headers", "readOnlyHint", "tools"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Do not load and then sanitize: even parsing a discarded project layer can read
    // files, expand environment variables or fail startup before the trust decision.
    internal Settings LoadRestricted(Settings? cliOverrides = null)
    {
        var userPath = ResolveUserConfigPath();
        var user = LoadIfExists(userPath);
        var layers = new LayerMerge(this, DefaultSettings.Get(), false, null);
        layers.Add(user);
        layers.Add(cliOverrides);
        var settings = layers.Merged;
        CheckHarness(settings, [(userPath, user), ("--harness", cliOverrides)]);
        CheckProfileProviders(settings, [(userPath, user)]);

        // Even a user-defined integration may resolve executables or load configuration in the cwd.
        return settings with
        {
            Restricted = true,
            Hooks = null,
            Mcp = null,
            Lsp = null,
            Jev = new JevSettings(Enabled: false),
            Tmux = null,
            Herdr = new HerdrSettings(Enabled: false),
            Handoff = null,
            Agents = null,
            Editor = null,
            Claude = null,
            Logging = null
        };
    }

    public Settings Load(
        string projectRoot,
        Settings? cliOverrides = null,
        string? xdgConfigHomeOverride = null,
        string? userHomeOverride = null,
        TextWriter? stderr = null)
    {
        var settings = DefaultSettings.Get();

        var userConfigPath = ResolveUserConfigPath(xdgConfigHomeOverride, userHomeOverride);
        var userSettings = LoadIfExists(userConfigPath);
        var projectConfigPath = ResolveProjectConfigPath(projectRoot);
        var projectSettings = LoadIfExists(projectConfigPath);
        var localConfigPath = ResolveProjectConfigPath(projectRoot, local: true);
        var localSettings = LoadIfExists(localConfigPath);

        var jevHintShown = false;
        if (projectSettings != null)
        {
            projectSettings = WithProjectRules(projectSettings, projectConfigPath, userConfigPath, ref jevHintShown, stderr);
        }

        if (localSettings != null)
        {
            localSettings = WithProjectRules(localSettings, localConfigPath, userConfigPath, ref jevHintShown, stderr);
        }

        var claudeHooksEnabled = cliOverrides?.Claude?.Hooks ??
                                 localSettings?.Claude?.Hooks ??
                                 projectSettings?.Claude?.Hooks ??
                                 userSettings?.Claude?.Hooks ??
                                 settings.Claude?.Hooks ??
                                 true;

        var home = userHomeOverride ?? UserProfile.GetHome();

        // Each layer prepends its hooks, so add Claude first to give CodeNinja precedence at the same scope.
        var layers = new LayerMerge(this, settings, claudeHooksEnabled, stderr);
        layers.AddClaudeHooks(Path.Combine(home, ".claude", "settings.json"));
        layers.Add(userSettings);
        layers.AddClaudeHooks(Path.Combine(projectRoot, ".claude", "settings.json"));
        layers.Add(projectSettings);
        layers.AddClaudeHooks(Path.Combine(projectRoot, ".claude", "settings.local.json"));
        layers.Add(localSettings);
        layers.Add(cliOverrides);

        var current = layers.Merged;
        current.Lsp?.ValidateMappings([
            (userConfigPath, userSettings?.Lsp),
            (projectConfigPath, projectSettings?.Lsp),
            (localConfigPath, localSettings?.Lsp),
            ("CLI overrides", cliOverrides?.Lsp)
        ]);
        CheckHarness(current, [(userConfigPath, userSettings), (projectConfigPath, projectSettings), (localConfigPath, localSettings), ("--harness", cliOverrides)]);
        CheckVerify(current, projectRoot,
            [(userConfigPath, userSettings), (projectConfigPath, projectSettings), (localConfigPath, localSettings), ("CLI overrides", cliOverrides)]);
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

    private static void CheckHarness(Settings merged, IEnumerable<(string Path, Settings? Settings)> layers)
    {
        if (merged.Harness is not { } harness) return;

        try
        {
            harness.ValidateEffective("effective settings", merged.Tools);
        }
        catch (SettingsValidationException ex)
        {
            // A missing list belongs to the custom preset, not a discarded list or an unrelated override.
            var (path, _) = layers.LastOrDefault(layer => ex.Key switch
            {
                "harness.tools" when harness.Tools is not null => layer.Settings?.Harness?.Tools is not null,
                "harness.repoMapTokens" => layer.Settings?.Harness?.RepoMapTokens is not null,
                _ => layer.Settings?.Harness?.Preset is not null
            });
            if (path is null) throw;
            throw new SettingsValidationException(path, ex.Key, ex.Reason);
        }
    }

    private static void CheckVerify(Settings merged, string projectRoot, IEnumerable<(string Path, Settings? Settings)> layers)
    {
        if (merged.Tools?.Verify is not { } verify) return;

        try
        {
            var sensitive = verify.Recipe is null ? null : SensitiveFiles.FromSettings(projectRoot, merged);
            verify.ValidateEffective("effective settings", projectRoot, sensitive);
        }
        catch (SettingsValidationException ex)
        {
            var (path, _) = layers.LastOrDefault(layer => ex.Key switch
            {
                VerifyToolSettings.SolutionKey when verify.Solution is not null => layer.Settings?.Tools?.Verify?.Solution is not null,
                VerifyToolSettings.RecipeKey when verify is { Mode: VerifyToolSettings.Snapshot, Solution: not null, Recipe: not null } =>
                    layer.Settings?.Tools?.Verify is { Solution: not null } or { Recipe: not null },
                VerifyToolSettings.RecipeKey when verify.Recipe is not null => layer.Settings?.Tools?.Verify?.Recipe is not null,
                _ when ex.Key.StartsWith(VerifyToolSettings.RecipeKey + ".", StringComparison.Ordinal) => layer.Settings?.Tools?.Verify?.Recipe is not null,
                _ => layer.Settings?.Tools?.Verify?.Mode is not null
            });
            if (path is null) throw;
            throw new SettingsValidationException(path, ex.Key, ex.Reason);
        }
    }

    // Validate after merging because a different layer may define the profile's provider.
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
                // A failed warning must not prevent startup.
            }
        }

        return settings;
    }

    private sealed class LayerMerge(SettingsLoader loader, Settings defaults, bool claudeHooksEnabled, TextWriter? stderr)
    {
        public Settings Merged { get; private set; } = defaults;

        public void Add(Settings? layer)
        {
            if (layer != null)
            {
                Merged = MergeSettings(Merged, layer);
            }
        }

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

    // A skipped .mcp.json entry must still mask lower layers, or a different server could run under that name.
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

    // A project may disable Jev or clear its key, but only the user can opt in. Never log the key's value.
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

        // Keep warnings in DecisionPointId order.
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

        if (jev.Agy?.Dialog?.Enabled == true)
        {
            jev = jev with { Agy = jev.Agy with { Dialog = jev.Agy.Dialog with { Enabled = null } } };
            WarnIgnoredJevKey(filePath, "jev.agy.dialog.enabled", "turn a Jev decision point on", stderr, ignoredKeys);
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

    // A project must not control where the operator log is written or what it contains.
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
            // A failed warning must not prevent startup.
        }
    }

    private sealed record NativeMcpFile(McpSettings Settings, HashSet<string> Skipped);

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

            // Other clients share .mcp.json, so an unsupported key should only disqualify that server.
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

    private static string? OtherSpelling(Dictionary<string, string> spellings, string name)
    {
        return !spellings.TryAdd(name, name) && spellings[name] != name ? spellings[name] : null;
    }

    // MCP names ignore case even when the lower layer's dictionary uses ordinal comparisons.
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

    // XDG requires absolute paths. A relative path would put user settings in the working directory.
    public static string ResolveUserConfigPath(string? xdgConfigHomeOverride = null, string? userHomeOverride = null)
    {
        var xdgConfigHome = XdgConfigHome(xdgConfigHomeOverride, userHomeOverride);

        if (string.IsNullOrWhiteSpace(xdgConfigHome) || !Path.IsPathFullyQualified(xdgConfigHome))
        {
            var home = userHomeOverride ?? UserProfile.GetHome();
            xdgConfigHome = Path.Combine(home, ".config");
        }

        return SettingsPath(Path.Combine(xdgConfigHome, "codeninja"));
    }

    internal static string ResolveProjectConfigPath(string projectRoot, bool local = false)
    {
        return SettingsPath(Path.Combine(projectRoot, ".codeninja"), local);
    }

    // A seeded JSON file must not shadow the user's JSONC file.
    private static string SettingsPath(string directory, bool local = false)
    {
        var name = local ? "settings.local" : "settings";
        var jsonc = Path.Combine(directory, name + ".jsonc");
        return File.Exists(jsonc) ? jsonc : Path.Combine(directory, name + ".json");
    }

    // A home override must isolate the caller from the process's XDG_CONFIG_HOME.
    private static string? XdgConfigHome(string? xdgConfigHomeOverride, string? userHomeOverride)
    {
        if (!string.IsNullOrWhiteSpace(xdgConfigHomeOverride))
        {
            return xdgConfigHomeOverride;
        }

        return string.IsNullOrWhiteSpace(userHomeOverride) ? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") : null;
    }

    public static Settings LoadAndValidateSettingsFile(string filePath)
    {
        return ReadSettingsFile(filePath, keepRaw: false).Settings;
    }

    // The editor needs the exact text that passed validation.
    public static SettingsFile LoadSettingsFile(string filePath)
    {
        return ReadSettingsFile(filePath, keepRaw: true);
    }

    private static SettingsFile ReadSettingsFile(string filePath, bool keepRaw)
    {
        return ParseSettingsText(filePath, File.ReadAllText(filePath), keepRaw);
    }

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

            settings.Harness?.Validate(filePath);
            settings.Tools?.Verify?.ValidateLayer(filePath);
            settings.Lsp?.ValidateMappings([(filePath, settings.Lsp)]);
            return new SettingsFile(
                WithUnsetKeysNormalized(settings, document.RootElement),
                jsonText,
                keepRaw ? document.RootElement.Clone() : default);
        }
    }

    // Otherwise record defaults would override lower layers even for keys this file never set.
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

    private static HookSettings OnlySetKeys(HookSettings hooks, HashSet<string> set)
    {
        return hooks with
        {
            AskDefault = set.Contains("askDefault") ? hooks.AskDefault : null,
            MaxStopContinuations = set.Contains("maxStopContinuations") ? hooks.MaxStopContinuations : null
        };
    }

    private static ClaudeSettings OnlySetKeys(ClaudeSettings claude, HashSet<string> set)
    {
        return new ClaudeSettings(
            set.Contains("hooks") ? claude.Hooks : null,
            set.Contains("skills") ? claude.Skills : null,
            set.Contains("agents") ? claude.Agents : null);
    }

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

    private static SearchSettings OnlySetKeys(SearchSettings search, HashSet<string> set)
    {
        return search with { RespectIgnore = set.Contains("respectIgnore") ? search.RespectIgnore : null };
    }

    private static CodeIntelSettings OnlySetKeys(CodeIntelSettings codeIntel, HashSet<string> set)
    {
        return new CodeIntelSettings(set.Contains("repoMapTokens") ? codeIntel.RepoMapTokens : null);
    }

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

    // Declare leaf rules first because static fields initialize in declaration order.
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

    private static readonly FrozenDictionary<string, Rule> _verifyRecipeRules = Rules(new()
    {
        { "inputs", _nonEmptyStrings },
        { "exclude", _nonEmptyStrings },
        { "outputs", _nonEmptyStrings },
        { "build", _nonEmptyStrings },
        { "test", _nonEmptyStrings },
        { "filterargs", _nonEmptyStrings },
        { "environment", OneOf([VerifyRecipeSettings.Development, VerifyRecipeSettings.Isolated]) },
        { "reuse", _booleanValue }
    });

    private static void CheckVerifyRecipe(string file, string key, JsonElement value)
    {
        CheckValueKind(file, key, value, JsonValueKind.Object);
        ValidateObject(file, key, value, _verifyRecipeRules, safeNames: true);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
        {
            if (!names.Add(property.Name))
                throw new SettingsValidationException(file, $"{key}.{property.Name}", "Duplicate Verify recipe key");
        }
    }

    private static readonly FrozenDictionary<string, Rule> _verifyToolRules = Rules(new()
    {
        { "mode", OneOf([VerifyToolSettings.Off, VerifyToolSettings.Live, VerifyToolSettings.Snapshot]) },
        { "solution", _stringValue },
        { "recipe", CheckVerifyRecipe }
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
        { "zsh", Object(_shellToolRules) },
        { "powershell", Object(_shellToolRules) },
        { "read", Object(_readToolRules) },
        { "verify", Object(_verifyToolRules) },
        {
            "shell", (f, k, v) =>
            {
                if (v.ValueKind != JsonValueKind.String || ReadString(f, k, v) is not (Shells.Bash or Shells.Zsh or Shells.PowerShell))
                {
                    throw new SettingsValidationException(f, k, $"Expected '{Shells.Bash}', '{Shells.Zsh}' or '{Shells.PowerShell}' for key '{k}'");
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

    private static readonly FrozenDictionary<string, Rule> _herdrRules = Rules(new()
    {
        { "enabled", _booleanValue },
        { "metadata", _booleanValue },
        { "panes", _booleanValue },
        { "core", _booleanValue },
        { "panel", _booleanValue }
    });

    private static readonly FrozenDictionary<string, Rule> _chatRules = Rules(new()
    {
        { "maxmessagechars", PositiveInt("") },
        { "maxmessages", IntRange(0, int.MaxValue) },
        { "maxdeliverymessages", PositiveInt("") },
        { "maxwakeruns", IntRange(0, 1000) }
    });

    private static readonly FrozenDictionary<string, Rule> _contextRules = Rules(new()
    {
        { "warnpercent", IntRange(1, 100) },
        { "handoffpercent", IntRange(1, 100) },
        { "maxhandoffs", IntRange(0, 100) },
        { "modelmeter", _booleanValue },
        { "archive", _booleanValue }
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

    // A denied provider may be a custom one, so its name need not be known here.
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

    private static readonly FrozenDictionary<string, Rule> _interactiveRunnerRules = Rules(new()
    {
        { "interactive", _booleanValue },
        { "idleminutes", PositiveInt("") }
    });

    private static readonly FrozenDictionary<string, Rule> _questionRules = Rules(new()
    {
        { "timeoutminutes", PositiveInt("") },
        { "maxperwindow", IntRange(0, 1000) }
    });

    private static readonly FrozenDictionary<string, Rule> _agentsRules = Rules(new()
    {
        { "routing", Object(_routingRules) },
        { "claude", Object(_interactiveRunnerRules) },
        { "agy", Object(_interactiveRunnerRules) },
        { "questions", Object(_questionRules) },
        {
            "runners", (f, k, v) =>
            {
                // Agent types are discovered later, so we cannot validate their names here.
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
        { "agy", JevGroup("dialog") },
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
        { "exposure", OneOf([McpSettings.DefaultExposure, McpSettings.Discovery]) },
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
        { "args", _stringArray },
        { "languageids", CheckLspLanguageIds },
        { "rootmarkers", CheckLspRootMarkers }
    });

    private static readonly Rule _lspServer = Object(_lspServerRules, safeNames: true);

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

    private static readonly FrozenDictionary<string, Rule> _pricingRules = Rules(new()
    {
        { "version", PositiveInt("") },
        { "input", CheckRate },
        { "output", CheckRate },
        { "cachedinput", CheckRate },
        { "cachewrite", CheckRate }
    });

    private static void CheckRate(string filePath, string key, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var rate) || rate is < 0 or > 1_000_000)
        {
            throw new SettingsValidationException(filePath, key, "Expected a rate from 0 to 1000000 USD per million tokens");
        }
    }

    private static void ValidatePricing(string filePath, string key, JsonElement value)
    {
        CheckValueKind(filePath, key, value, JsonValueKind.Object);
        ValidateObject(filePath, key, value, _pricingRules);
        foreach (var name in new[] { "version", "input", "output" })
        {
            if (!value.EnumerateObject().Any(p => name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new SettingsValidationException(filePath, $"{key}.{name}", $"Missing required key '{key}.{name}'");
            }
        }
    }

    // Recognize obsolete keys so users get migration advice instead of an unknown-key error.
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
        { "pricing", ValidatePricing },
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

    // Harness profiles run an external CLI, so API request options cannot apply.
    private static readonly FrozenSet<string> _requestKeys = new[]
    {
        "sampling", "promptvariant", "editformat", "extras", "contextwindow", "looplimit", "pricing"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, Rule> _providerRules = Rules(new()
    {
        { "endpoint", _stringValue },
        { "apikey", _stringValue },
        {
            "protocol", (f, k, v) =>
            {
                CheckValueKind(f, k, v, JsonValueKind.String);
                var protocol = ReadString(f, k, v);

                // Leave blanks for protocol selection: ChatGPT sign-in uses Responses instead of Chat Completions.
                if (!string.IsNullOrWhiteSpace(protocol) && !Profile.Protocols.Contains(protocol, StringComparer.OrdinalIgnoreCase))
                {
                    throw new SettingsValidationException(f, k, $"'{protocol}' is not supported; protocol must be {QuotedChoices(Profile.Protocols)}");
                }
            }
        },
        { "auth", OneOf([ProviderDefinition.ChatGptAuth]) }
    });

    // .NET logging filters reject category patterns with more than one wildcard.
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
        { "harness", Section("harness", Rules(new()
        {
            { "preset", _stringValue },
            { "repomaptokens", IntRange(0, int.MaxValue) },
            { "tools", _nonEmptyStrings }
        })) },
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

    // Rule names must be lowercase because ValidateObject normalizes keys before lookup.
    private static FrozenDictionary<string, Rule> Rules(Dictionary<string, Rule> rules)
    {
        return rules.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static Rule Section(string name, FrozenDictionary<string, Rule> rules, bool safeNames = false)
    {
        return (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Object);
            ValidateObject(f, name, v, rules, safeNames);
        };
    }

    private static Rule Object(FrozenDictionary<string, Rule> rules, bool safeNames = false)
    {
        return (f, k, v) =>
        {
            CheckValueKind(f, k, v, JsonValueKind.Object);
            ValidateObject(f, k, v, rules, safeNames);
        };
    }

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

    private static void CheckLspServers(string filePath, string key, JsonElement value)
    {
        CheckValueKind(filePath, key, value, JsonValueKind.Object);

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in Properties(filePath, key, value))
        {
            var name = DisplayText.Safe(server.Name);
            var serverKey = $"{key}.{name}";
            if (server.Name.Length == 0 || server.Name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                throw new SettingsValidationException(filePath, serverKey, "Expected a non-empty server id without whitespace or control characters");
            }

            if (!ids.Add(server.Name))
            {
                throw new SettingsValidationException(filePath, serverKey, $"Duplicate server id '{name}' (ids are unique ignoring case)");
            }

            _lspServer(filePath, serverKey, server.Value);
            var fields = server.Value.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!fields.Contains("command"))
            {
                throw new SettingsValidationException(filePath, $"{serverKey}.command", $"Missing required key '{serverKey}.command'");
            }

            if (!fields.Contains("languageIds") && !LspSettings.BuiltInServerIds.Contains(server.Name, StringComparer.OrdinalIgnoreCase))
            {
                throw new SettingsValidationException(filePath, $"{serverKey}.languageIds", "Custom servers need a map of extensions to language IDs, e.g. {\".c\": \"c\"}");
            }
        }
    }

    private static void CheckLspLanguageIds(string filePath, string key, JsonElement value)
    {
        CheckValueKind(filePath, key, value, JsonValueKind.Object);
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in Properties(filePath, key, value))
        {
            var extension = mapping.Name;
            if (extension.Length < 2 || extension[0] != '.' || extension.AsSpan(1).ContainsAny("./\\*?:") ||
                extension.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                throw new SettingsValidationException(filePath, key, $"Expected a single file extension like '.cpp', got '{DisplayText.Safe(extension)}'");
            }

            if (!extensions.Add(extension))
            {
                throw new SettingsValidationException(filePath, key, $"Duplicate extension '{DisplayText.Safe(extension)}' (extensions are unique ignoring case)");
            }

            if (mapping.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(ReadString(filePath, key, mapping.Value)))
            {
                throw new SettingsValidationException(filePath, key, $"Expected a non-blank language ID for '{DisplayText.Safe(extension)}'");
            }
        }

        if (extensions.Count == 0)
        {
            throw new SettingsValidationException(filePath, key, "Expected at least one extension mapped to a language ID");
        }
    }

    private static void CheckLspRootMarkers(string filePath, string key, JsonElement value)
    {
        _nonEmptyStrings(filePath, key, value);
        foreach (var item in value.EnumerateArray())
        {
            var marker = item.GetString()!;
            var name = marker.StartsWith("*.", StringComparison.Ordinal) ? marker[2..] : marker;
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.AsSpan().ContainsAny("/\\*?:") || name.Any(char.IsControl))
            {
                throw new SettingsValidationException(filePath, key, $"Expected a file or directory name or '*.suffix', got '{DisplayText.Safe(marker)}'");
            }
        }
    }

    // Only check for duplicate names within a file. Across layers, the same name is an override.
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

    // Match the deserializer: the last occurrence of a key wins, ignoring case.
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

    private static Rule NoLongerAProfileKey(string name)
    {
        return (f, k, _) => throw new SettingsValidationException(
            f,
            k,
            $"'{name}' is no longer a profile key; define the provider under providers.<name>");
    }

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

    // Reading Name can fail on an unpaired surrogate. Report the enclosing object since the key is unreadable.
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

    // Callers check ValueKind first, so an InvalidOperationException here indicates an invalid surrogate.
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

    private static string QuotedChoices(IReadOnlyList<string> values)
    {
        var quoted = values.Select(value => $"'{value}'").ToArray();

        return quoted.Length == 1 ? quoted[0] : $"{string.Join(", ", quoted[..^1])} or {quoted[^1]}";
    }

    // Decode free-form extras now so unpaired surrogates fail at load time, not during a request.
    // JsonDocument's depth limit bounds the recursion.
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

    public static Settings MergeSettings(Settings lower, Settings higher)
    {
        return new Settings(
            higher.DefaultProfile ?? lower.DefaultProfile,
            MergeProfiles(lower.Profiles, higher.Profiles),
            MergeDictionary(lower.Providers, higher.Providers, StringComparer.Ordinal),
            MergeObjects(lower.Tools, higher.Tools, (l, h) => new ToolSettings(
                ToolLimitOverride(h.MaxResultChars) ?? l.MaxResultChars,
                ToolLimitOverride(h.MaxIterations) ?? l.MaxIterations,
                ToolLimitOverride(h.TimeoutSeconds) ?? l.TimeoutSeconds,
                MergeShellTool(l.Bash, h.Bash, (timeout, prefixes) => new BashToolSettings(timeout, prefixes)),
                h.Shell ?? l.Shell,
                MergeShellTool(l.PowerShell, h.PowerShell, (timeout, prefixes) => new PowerShellToolSettings(timeout, prefixes)),
                h.MaxRepairs ?? l.MaxRepairs,
                MergeObjects(l.Read, h.Read, (lr, hr) => new ReadToolSettings(hr.MaxFullChars ?? lr.MaxFullChars)),
                MergeShellTool(l.Zsh, h.Zsh, (timeout, prefixes) => new ZshToolSettings(timeout, prefixes)),
                // An explicit recipe is one value; never inherit missing fields from another layer.
                MergeObjects(l.Verify, h.Verify, (lv, hv) => new VerifyToolSettings(hv.Mode ?? lv.Mode, hv.Solution ?? lv.Solution, hv.Recipe ?? lv.Recipe)))),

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
                h.MaxHandoffs ?? l.MaxHandoffs,
                h.ModelMeter ?? l.ModelMeter,
                h.Archive ?? l.Archive)),

            MergeObjects(lower.Handoff, higher.Handoff, (l, h) => new HandoffSettings(h.TestCommands ?? l.TestCommands)),

            MergeObjects(lower.Agents, higher.Agents, (l, h) => new AgentsSettings(
                MergeRunners(l.Runners, h.Runners),
                MergeObjects(l.Routing, h.Routing, (lr, hr) => new RoutingSettings(
                    hr.Policy ?? lr.Policy,
                    UnionPatterns(lr.DeniedProviders, hr.DeniedProviders))),
                MergeObjects(l.Claude, h.Claude, InteractiveRunnerSettings.Merge),
                MergeObjects(l.Questions, h.Questions, (lq, hq) => new QuestionSettings(
                    hq.TimeoutMinutes ?? lq.TimeoutMinutes,
                    hq.MaxPerWindow ?? lq.MaxPerWindow)),
                MergeObjects(l.Agy, h.Agy, InteractiveRunnerSettings.Merge))),

            MergeObjects(lower.Lsp, higher.Lsp, (l, h) => new LspSettings(MergeDictionary(l.Servers, h.Servers), h.Timeout ?? l.Timeout)),
            MergeObjects(lower.Logging, higher.Logging, (l, h) => new LoggingSettings(MergeDictionary(l.LogLevel, h.LogLevel), h.File ?? l.File)),
            MergeObjects(lower.Editor, higher.Editor, (l, h) => new EditorSettings(h.Variable ?? l.Variable)),
            MergeObjects(lower.Tmux, higher.Tmux, (l, h) => new TmuxSettings(h.Enabled ?? l.Enabled, h.StatusPane ?? l.StatusPane)),
            MergeObjects(lower.Chat, higher.Chat, (l, h) => new ChatSettings(
                h.MaxMessageChars ?? l.MaxMessageChars,
                h.MaxMessages ?? l.MaxMessages,
                h.MaxDeliveryMessages ?? l.MaxDeliveryMessages,
                h.MaxWakeRuns ?? l.MaxWakeRuns)),
            MergeObjects(lower.Herdr, higher.Herdr, (l, h) => new HerdrSettings(h.Enabled ?? l.Enabled, h.Metadata ?? l.Metadata, h.Panes ?? l.Panes, h.Core ?? l.Core, h.Panel ?? l.Panel)),
            higher.Effort ?? lower.Effort,
            MergeObjects(lower.Harness, higher.Harness, HarnessSettings.Merge)
        );
    }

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

    private static T? MergeShellTool<T>(T? lower, T? higher, Func<int?, IReadOnlyList<string>?, T> create)
        where T : class, IShellToolSettings
    {
        return MergeObjects(lower, higher, (l, h) => create(h.Timeout ?? l.Timeout, h.ReadOnlyPrefixes ?? l.ReadOnlyPrefixes));
    }

    // Preserve positions on override because startup tries profiles in list order.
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

    // Zero inherits for maxIterations and timeoutSeconds; a negative override resets them to their defaults.
    internal static int? ToolLimitOverride(int? value)
    {
        return value is 0 ? null : value;
    }

    // A project must not be able to remove a user's sensitive file patterns or denied providers.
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
            Agy: MergeObjects(l.Agy, h.Agy, (lg, hg) => new JevAgySettings(MergeJevPoint(lg.Dialog, hg.Dialog))),
            Input: MergeObjects(l.Input, h.Input, (lg, hg) => new JevInputSettings(MergeJevPoint(lg.Escalate, hg.Escalate), MergeJevPoint(lg.Reply, hg.Reply)))));
    }

    private static JevDecisionPointSettings? MergeJevPoint(JevDecisionPointSettings? lower, JevDecisionPointSettings? higher)
    {
        return MergeObjects(lower, higher, (l, h) => new JevDecisionPointSettings(h.Threshold ?? l.Threshold, h.Enabled ?? l.Enabled));
    }

    private static McpSettings? MergeMcp(McpSettings? lower, McpSettings? higher)
    {
        return MergeObjects(lower, higher, (l, h) => new McpSettings(
            MergeDictionary(l.Servers, h.Servers), h.ConnectTimeout ?? l.ConnectTimeout, h.Exposure ?? l.Exposure));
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

    // Claude hooks must not override CodeNinja's ask policy or stop continuation limit.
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
            // A failed warning must not prevent startup.
        }
    }

    private static Settings MergeHooks(Settings settings, HookSettings claudeHooks)
    {
        var mergedHooks = MergeHooksInternal(settings.Hooks, claudeHooks);

        return settings with { Hooks = mergedHooks };
    }
}
