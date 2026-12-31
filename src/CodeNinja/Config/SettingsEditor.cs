using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Config;

public sealed record SettingsKey(string Name, bool Live, string Default, bool Joined = false)
{
    internal string[] Path { get; } = Name.Split('.');
}

public sealed record SettingsValue(SettingsKey Key, string Value, SettingsLayer Source);

public sealed record SettingsLayerValue(SettingsLayer Layer, string Path, string Value, bool Ignored);

public sealed record SettingsKeyValue(SettingsKey Key, string Value);

public sealed record SettingsKeyLayers(IReadOnlyList<SettingsLayerValue> Layers, SettingsValue Effective);

public sealed record SettingsChange(
    SettingsKey Key,
    string Path,
    string? Value,
    string? OverriddenBy,
    Settings? Effective);

public sealed partial class SettingsEditor
{
    private const string _None = "(none)";

    // Hand-edited files stay readable: characters such as '<', '&' and non-ASCII letters are written as they are.
    private static readonly JsonSerializerOptions _writeOptions = new()
    {
        WriteIndented = true,
        IndentSize = 2,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = CommonJsonContext.Default
    };

    private readonly string _projectRoot;
    private readonly string? _userHomeOverride;
    private readonly string? _xdgConfigHomeOverride;

    internal bool Restricted { get; init; }

    public SettingsEditor(string projectRoot, string? xdgConfigHomeOverride = null, string? userHomeOverride = null)
    {
        _projectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        _xdgConfigHomeOverride = xdgConfigHomeOverride;
        _userHomeOverride = userHomeOverride;
    }

    public static IReadOnlyList<SettingsKey> Catalog { get; } = BuildCatalog();

    public static SettingsKey? Find(string name)
    {
        return Catalog.FirstOrDefault(key => string.Equals(key.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private string PathOf(SettingsLayer layer)
    {
        return layer switch
        {
            SettingsLayer.User => SettingsLoader.ResolveUserConfigPath(_xdgConfigHomeOverride, _userHomeOverride),
            SettingsLayer.Project => SettingsLoader.ResolveProjectConfigPath(_projectRoot),
            SettingsLayer.Local => SettingsLoader.ResolveProjectConfigPath(_projectRoot, local: true),
            _ => throw new ArgumentOutOfRangeException(nameof(layer), layer, "The defaults have no file.")
        };
    }

    public Settings Effective()
    {
        return Merge(ReadLayers());
    }

    public IReadOnlyList<SettingsValue> List()
    {
        var layers = ReadLayers();
        var merged = Merged(Merge(layers));

        return Catalog.Select(key => new SettingsValue(key, EffectiveText(merged, key), Source(layers, key))).ToArray();
    }

    public static IReadOnlyList<SettingsKeyValue> Values(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var merged = Merged(settings);

        return Catalog.Select(key => new SettingsKeyValue(key, EffectiveText(merged, key))).ToArray();
    }

    public SettingsKeyLayers Show(SettingsKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var layers = ReadLayers();
        var values = new List<SettingsLayerValue>();
        foreach (var layer in layers)
        {
            if (RawValue(layer, key) is { } value)
            {
                values.Add(new SettingsLayerValue(layer.Kind, layer.Path, Text(value), IsIgnored(layer.Kind, key, value)));
            }
        }

        var effective = new SettingsValue(key, EffectiveText(Merged(Merge(layers)), key), Source(layers, key));

        return new SettingsKeyLayers(values, effective);
    }

    public SettingsChange Set(SettingsLayer target, string name, string valueText)
    {
        ArgumentNullException.ThrowIfNull(valueText);
        var key = Require(name);
        var path = TargetPath("set", key.Name, target);
        var value = ParseValue(valueText);

        if (target != SettingsLayer.User && IsJevSwitch(key) && value?.GetValueKind() == JsonValueKind.True)
        {
            throw new SettingsEditException(
                $"cannot set {key.Name} in '{DisplayText.Safe(path)}': only user settings can turn Jev or a decision point on");
        }

        if (target != SettingsLayer.User && IsUserOnly(key))
        {
            throw new SettingsEditException($"cannot set {key.Name} in '{DisplayText.Safe(path)}': only user settings can {UserOnlyAction(key)}");
        }

        var text = Edit("set", key.Name, path, key.Path, root => SetValue(root, key, value));
        Action<Settings>? check = key.Name switch
        {
            "defaultProfile" => written => CheckKnownProfile(target, key, written),
            "effort" => written => CheckEffort(target, written.Effort!),
            _ => VerifyCheck(target, key) ?? HarnessCheck(target, key)
        };
        Write("set", key.Name, path, text, check);

        return Changed(target, key, path, value is null ? "null" : Text(value));
    }

    public SettingsChange Unset(SettingsLayer target, string name)
    {
        var key = Require(name);
        var path = TargetPath("unset", key.Name, target);

        if (!File.Exists(path))
        {
            throw NotSet(key, path);
        }

        var text = Edit("unset", key.Name, path, key.Path, root =>
        {
            if (!RemoveValue(root, key.Path))
            {
                throw NotSet(key, path);
            }
        });

        Write("unset", key.Name, path, text, VerifyCheck(target, key) ?? HarnessCheck(target, key));

        return Changed(target, key, path, null);
    }

    private Action<Settings>? VerifyCheck(SettingsLayer target, SettingsKey key)
    {
        if (Restricted || key.Name is not (VerifyToolSettings.ModeKey or VerifyToolSettings.SolutionKey or VerifyToolSettings.RecipeKey or "search.sensitiveFiles"))
        {
            return null;
        }

        return written =>
        {
            var layers = LayersWithWrite(target, written);
            try
            {
                ValidateVerify(Merge(layers.Where(layer => layer.Kind <= target)), target, key);
                if (layers[^1].Kind > target)
                {
                    ValidateVerify(Merge(layers), target, key);
                }
            }
            catch (SettingsValidationException ex)
            {
                throw new SettingsEditException($"{ex.Reason}. Configure only a solution for live mode or exactly one of solution and recipe for snapshot mode.");
            }
        };
    }

    private void ValidateVerify(Settings settings, SettingsLayer target, SettingsKey key)
    {
        if (settings.Tools?.Verify is not { } verify || key.Name == "search.sensitiveFiles" && verify.Recipe is null) return;
        var sensitive = verify.Recipe is null ? null : SensitiveFiles.FromSettings(_projectRoot, settings);
        verify.ValidateEffective(PathOf(target), _projectRoot, sensitive);
    }

    private Layer[] LayersWithWrite(SettingsLayer target, Settings written)
    {
        var layers = ReadLayers();
        layers.RemoveAll(layer => layer.Kind == target);
        layers.Add(new Layer(target, PathOf(target), written, default));
        return layers.OrderBy(layer => layer.Kind).ToArray();
    }

    private Action<Settings>? HarnessCheck(SettingsLayer target, SettingsKey key)
    {
        if (key.Name != "tools.shell" && !key.Name.StartsWith("harness.", StringComparison.Ordinal))
        {
            return null;
        }

        return written =>
        {
            var ordered = LayersWithWrite(target, written);
            try
            {
                // The edit must work both at its own scope and with this project's overrides.
                var throughTarget = Merge(ordered.Where(layer => layer.Kind <= target));
                throughTarget.Harness?.ValidateEffective(PathOf(target), throughTarget.Tools);
                if (ordered[^1].Kind > target)
                {
                    var effective = Merge(ordered);
                    effective.Harness?.ValidateEffective(PathOf(target), effective.Tools);
                }
            }
            catch (SettingsValidationException ex)
            {
                throw new SettingsEditException($"{ex.Reason}. Edit related harness keys together in settings.json.");
            }
        };
    }

    // A missing home directory must not redirect user settings into the working directory.
    private string TargetPath(string verb, string subject, SettingsLayer target)
    {
        if (Restricted && target != SettingsLayer.User)
        {
            throw new SettingsEditException("Project settings require project trust.");
        }

        var path = PathOf(target);

        return Path.IsPathFullyQualified(path)
            ? path
            : throw new SettingsEditException($"cannot {verb} {subject}: no user settings folder");
    }

    private static SettingsEditException NotSet(SettingsKey key, string path)
    {
        return new SettingsEditException($"cannot unset {key.Name}: not set in '{DisplayText.Safe(path)}'");
    }

    public static SettingsKey Require(string name)
    {
        return Find(name) ?? throw new SettingsEditException($"unknown setting '{DisplayText.Safe(name)}'; type /config to list the settings");
    }

    private static JsonNode? ParseValue(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }

    private static string Edit(string verb, string subject, string path, string[] keyPath, Action<JsonObject> change)
    {
        string? current = null;
        if (File.Exists(path))
        {
            try
            {
                current = SettingsLoader.LoadSettingsFile(path).Text;
            }
            catch (SettingsValidationException ex)
            {
                throw new SettingsEditException($"cannot {verb} {subject}: {ex.Message}");
            }
            catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
            {
                throw new SettingsEditException($"cannot {verb} {subject}: cannot read '{DisplayText.Safe(path)}': {DisplayText.Safe(ex.Message)}");
            }
        }

        try
        {
            var root = current is null ? new JsonObject() : JsonNode.Parse(current, documentOptions: SettingsJsonContext.DocumentOptions)!.AsObject();
            change(root);

            return current is not null && EditCommentedSettings(current, root, keyPath) is { } edited
                ? edited
                : root.ToJsonString(_writeOptions) + "\n";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException)
        {
            // A name repeated with the same spelling, or a string that cannot be encoded.
            throw new SettingsEditException($"cannot {verb} {subject}: {DisplayText.Safe(ex.Message)}");
        }
    }

    private static void SetValue(JsonObject root, SettingsKey key, JsonNode? value)
    {
        var current = root;
        foreach (var segment in key.Path[..^1])
        {
            if (LastMatch(current, segment) is not { } existing)
            {
                var created = new JsonObject();
                current[segment] = created;
                current = created;
            }
            else
            {
                current = current[existing] as JsonObject
                          ?? throw new SettingsEditException($"cannot set {key.Name}: '{DisplayText.Safe(existing)}' is not an object");
            }
        }

        var leaf = key.Path[^1];
        if (LastMatch(current, leaf) is not { } last)
        {
            current[leaf] = value;

            return;
        }

        foreach (var other in Matches(current, leaf).Where(n => n != last).ToArray())
        {
            current.Remove(other);
        }

        current.SetAt(current.IndexOf(last), leaf, value);
    }

    private static bool RemoveValue(JsonObject root, string[] path)
    {
        var chain = new List<(JsonObject Parent, string Name)>();
        var current = root;
        foreach (var segment in path[..^1])
        {
            if (LastMatch(current, segment) is not { } name || current[name] is not JsonObject child)
            {
                return false;
            }

            chain.Add((current, name));
            current = child;
        }

        var matches = Matches(current, path[^1]).ToArray();

        if (matches.Length == 0)
        {
            return false;
        }

        foreach (var name in matches)
        {
            current.Remove(name);
        }

        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var (parent, name) = chain[i];

            if (parent[name] is JsonObject { Count: 0 })
            {
                parent.Remove(name);
            }
            else
            {
                break;
            }
        }

        return true;
    }

    private static IEnumerable<string> Matches(JsonObject node, string name)
    {
        return node.Select(p => p.Key).Where(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
    }

    // The deserializer lets the last of several same-named keys win, so edits go to that one.
    private static string? LastMatch(JsonObject node, string name)
    {
        return Matches(node, name).LastOrDefault();
    }

    // Validate a temporary file beside the target so a failed edit leaves the original intact.
    private static void Write(
        string verb,
        string subject,
        string path,
        string text,
        Action<Settings>? check)
    {
        var target = ResolveLink(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(target))!;
        var createdDirectory = !Directory.Exists(directory);
        var temp = AtomicFile.TempPathBeside(target);
        var published = false;
        try
        {
            Directory.CreateDirectory(directory);

            // Owner-only until it takes the target's mode: the file may hold literal apiKey values.
            AtomicFile.WriteNew(temp, AtomicFile.Utf8NoBom.GetBytes(text), ownerOnly: true);

            Settings written;
            try
            {
                written = SettingsLoader.LoadAndValidateSettingsFile(temp);
            }
            catch (SettingsValidationException ex)
            {
                throw new SettingsEditException($"cannot {verb} {subject}: {ex.Reason}");
            }

            check?.Invoke(written);

            AtomicFile.Replace(temp, target);
            published = true;
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            throw new SettingsEditException(
                $"cannot {verb} {subject}: cannot write '{DisplayText.Safe(path)}': {DisplayText.Safe(ex.Message)}");
        }
        finally
        {
            if (!published)
            {
                AtomicFile.TryDelete(temp);

                if (createdDirectory)
                {
                    try
                    {
                        Directory.Delete(directory);
                    }
                    catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
                    {
                    }
                }
            }
        }
    }

    private static string ResolveLink(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            return path;
        }
    }

    // A user-wide default must not depend on one project's profiles.
    private void CheckKnownProfile(SettingsLayer target, SettingsKey key, Settings written)
    {
        var name = written.DefaultProfile!;
        var profiles = Merge(ReadLayers(target)).Profiles ?? [];
        var profile = profiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

        if (profile is null)
        {
            throw new SettingsEditException(
                $"cannot set {key.Name}: unknown profile '{DisplayText.Safe(name)}'; known profiles: " +
                string.Join(", ", profiles.Select(p => DisplayText.Safe(p.Name))));
        }

        if (profile.IsSub)
        {
            throw new SettingsEditException($"cannot set {key.Name}: {ProfileResolver.SubProfileRefusal(profile.Name)}");
        }
    }

    // A higher layer may supply the default or all the profiles.
    private void CheckEffort(SettingsLayer target, string level)
    {
        var known = Merge(ReadLayers(target));
        if (known.DefaultProfile is { } name)
        {
            if (ProfileResolver.Find(known, name) is { IsSub: false } profile && profile.MatchEffort(level) is null)
            {
                throw new SettingsEditException($"cannot set effort: {profile.UnsupportedEffort(level)}");
            }

            return;
        }

        if (known.Profiles is { Count: > 0 } profiles && !profiles.Any(p => !p.IsSub && p.MatchEffort(level) is not null))
        {
            throw new SettingsEditException($"cannot set effort: no known main profile supports '{DisplayText.Safe(level)}'");
        }
    }

    // The change is already saved. An unreadable layer must not turn it into a failed edit.
    private SettingsChange Changed(SettingsLayer target, SettingsKey key, string path, string? value)
    {
        try
        {
            var layers = ReadLayers();
            var winner = key.Joined ? null : WinningLayer(layers, key);
            var overriddenBy = winner?.Kind > target ? winner.Path : null;

            return new SettingsChange(key, path, value, overriddenBy, Merge(layers));
        }
        catch (SettingsEditException)
        {
            return new SettingsChange(key, path, value, null, null);
        }
    }

    private List<Layer> ReadLayers(SettingsLayer through = SettingsLayer.Local)
    {
        var layers = new List<Layer>();
        foreach (var kind in new[] { SettingsLayer.User, SettingsLayer.Project, SettingsLayer.Local })
        {
            if (kind > through || Restricted && kind != SettingsLayer.User)
            {
                break;
            }

            var path = PathOf(kind);

            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var file = SettingsLoader.LoadSettingsFile(path);
                layers.Add(new Layer(kind, path, file.Settings, file.Raw));
            }
            catch (SettingsValidationException ex)
            {
                throw new SettingsEditException(ex.Message);
            }
            catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is JsonException)
            {
                throw new SettingsEditException($"cannot read '{DisplayText.Safe(path)}': {DisplayText.Safe(ex.Message)}");
            }
        }

        return layers;
    }

    private static Settings Merge(IEnumerable<Layer> layers)
    {
        var merged = DefaultSettings.Get();
        var hintShown = false;
        foreach (var layer in layers)
        {
            var settings = layer.Kind == SettingsLayer.User
                ? layer.Settings
                : SettingsLoader.WithoutProjectLogging(
                    SettingsLoader.WithProjectJevBraked(layer.Settings, layer.Path, string.Empty, ref hintShown, TextWriter.Null, null),
                    layer.Path,
                    TextWriter.Null,
                    null);

            merged = SettingsLoader.MergeSettings(merged, settings);
        }

        return merged;
    }

    private static JsonElement Merged(Settings settings)
    {
        return JsonSerializer.SerializeToElement(settings with { Profiles = null }, SettingsJsonContext.Default.Settings);
    }

    private static bool IsLayeredToolLimit(SettingsKey key) => key.Name is "tools.maxIterations" or "tools.timeoutSeconds";

    private static string EffectiveText(JsonElement merged, SettingsKey key)
    {
        return Navigate(merged, key.Path) is { ValueKind: not JsonValueKind.Null } value &&
               (!IsLayeredToolLimit(key) || value.GetInt32() > 0)
            ? Text(value)
            : key.Default;
    }

    private static SettingsLayer Source(IEnumerable<Layer> layers, SettingsKey key)
    {
        var winner = WinningLayer(layers, key);
        return winner is not null && SetsValue(winner, key) ? winner.Kind : SettingsLayer.Default;
    }

    // A changed preset can override a lower setting without supplying its own value.
    private static Layer? WinningLayer(IEnumerable<Layer> layers, SettingsKey key)
    {
        Layer? winner = null;
        string? preset = null;
        foreach (var layer in layers)
        {
            if (key.Name is "harness.tools" or "harness.repoMapTokens" &&
                layer.Settings.Harness is { } harness && harness.ChangesPreset(preset))
            {
                preset = harness.Preset;
                winner = layer;
            }
            else if (SetsValue(layer, key))
            {
                winner = layer;
            }
        }

        return winner;
    }

    private static bool SetsValue(Layer layer, SettingsKey key)
    {
        // Zero inherits the lower layer's limit. Keep the raw zero visible in the per-file list.
        return RawValue(layer, key) is { } raw && !IsIgnored(layer.Kind, key, raw) &&
               (!IsLayeredToolLimit(key) || SettingsLoader.ToolLimitOverride(raw.GetInt32()) != null);
    }

    private static JsonElement? RawValue(Layer layer, SettingsKey key)
    {
        return Navigate(layer.Raw, key.Path);
    }

    private static bool IsJevSwitch(SettingsKey key)
    {
        return key.Name.StartsWith("jev.", StringComparison.Ordinal) && key.Name.EndsWith(".enabled", StringComparison.Ordinal);
    }

    private static bool IsUserOnly(SettingsKey key)
    {
        return key.Name.StartsWith("logging.", StringComparison.Ordinal);
    }

    private static string UserOnlyAction(SettingsKey key)
    {
        return key.Name == "logging.file" ? "set the log file" : "set the operator log";
    }

    private static bool IsIgnored(SettingsLayer layer, SettingsKey key, JsonElement value)
    {
        return layer != SettingsLayer.User && (IsJevSwitch(key) && value.ValueKind == JsonValueKind.True || IsUserOnly(key));
    }

    private static JsonElement? Navigate(JsonElement element, string[] path)
    {
        var current = element;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            JsonElement? next = null;
            foreach (var property in current.EnumerateObject())
            {
                if (string.Equals(property.Name, segment, StringComparison.OrdinalIgnoreCase))
                {
                    next = property.Value;
                }
            }

            if (next is not { } found)
            {
                return null;
            }

            current = found;
        }

        return current;
    }

    private static string Text(JsonElement value)
    {
        return JsonSerializer.Serialize(value, CommonJsonContext.Relaxed.JsonElement);
    }

    private static string Text(JsonNode value)
    {
        return value.ToJsonString(JsonText.Relaxed);
    }

    private static IReadOnlyList<SettingsKey> BuildCatalog()
    {
        var hooks = new HookSettings();
        var jev = new JevSettings();
        var search = new SearchSettings();
        var claude = new ClaudeSettings();
        var keys = new List<SettingsKey>
        {
            new("defaultProfile", Live: false, _None),
            new("effort", Live: false, _None),
            new("tools.maxResultChars", Live: false, Json(ToolSettings.DefaultMaxResultChars)),
            new("tools.maxIterations", Live: false, "unlimited"),
            new("tools.timeoutSeconds", Live: false, Json(ToolSettings.DefaultTimeoutSeconds)),
            new("tools.maxRepairs", Live: false, Json(ToolSettings.DefaultMaxRepairs)),
            new("tools.shell", Live: false, Json(Shells.PlatformDefault())),
            new("tools.bash.timeout", Live: false, Json(BashToolSettings.DefaultTimeoutSeconds)),
            new("tools.bash.readOnlyPrefixes", Live: false, Json(BashToolSettings.DefaultReadOnlyPrefixes)),
            new("tools.zsh.timeout", Live: false, Json(ZshToolSettings.DefaultTimeoutSeconds)),
            new("tools.zsh.readOnlyPrefixes", Live: false, Json(ZshToolSettings.DefaultReadOnlyPrefixes)),
            new("tools.powershell.timeout", Live: false, Json(PowerShellToolSettings.DefaultTimeoutSeconds)),
            new("tools.powershell.readOnlyPrefixes", Live: false, Json(PowerShellToolSettings.DefaultReadOnlyPrefixes)),
            new("tools.read.maxFullChars", Live: false, Json(ReadToolSettings.DefaultMaxFullChars)),
            new(VerifyToolSettings.ModeKey, Live: false, Json(VerifyToolSettings.Off)),
            new(VerifyToolSettings.SolutionKey, Live: false, _None),
            new(VerifyToolSettings.RecipeKey, Live: false, _None),
            new("hooks.askDefault", Live: false, Json(hooks.AskDefault)),
            new("hooks.maxStopContinuations", Live: true, Json(hooks.MaxStopContinuations)),
            new("jev.enabled", Live: false, Json(false)),
            new("jev.timeout", Live: false, Json(jev.Timeout)),
            new("jev.preview", Live: false, Json(jev.Preview)),
            new("jev.model", Live: false, Json(jev.Model))
        };

        foreach (var point in new[] { "search.rerank", "subagent.route", "skill.hint", "hook.askBrake", "claude.dialog", "agy.dialog", "input.escalate", "input.reply" })
        {
            // An unset point is on once Jev is, at DecisionPoint.DefaultThreshold.
            keys.Add(new SettingsKey($"jev.{point}.enabled", Live: false, Json(true)));
            keys.Add(new SettingsKey($"jev.{point}.threshold", Live: false, Json(0.7)));
        }

        keys.AddRange(
        [
            new SettingsKey("mcp.connectTimeout", Live: false, Json(McpSettings.DefaultConnectTimeout)),
            new SettingsKey("mcp.exposure", Live: false, Json(McpSettings.DefaultExposure)),
            new SettingsKey("codeIntel.repoMapTokens", Live: false, Json(new CodeIntelSettings().RepoMapTokens)),
            new SettingsKey("harness.preset", Live: false, Json("standard")),
            new SettingsKey("harness.repoMapTokens", Live: false, _None),
            new SettingsKey("harness.tools", Live: false, _None),
            new SettingsKey("lsp.timeout", Live: false, Json(LspSettings.DefaultTimeout)),
            new SettingsKey("search.respectIgnore", Live: false, Json(search.RespectIgnore)),
            new SettingsKey("search.sensitiveFiles", Live: false, Json(SearchSettings.DefaultSensitiveFiles), Joined: true),
            new SettingsKey("claude.hooks", Live: false, Json(claude.Hooks)),
            new SettingsKey("claude.skills", Live: false, Json(claude.Skills)),
            new SettingsKey("claude.agents", Live: false, Json(claude.Agents)),
            new SettingsKey("context.warnPercent", Live: true, Json(ContextSettings.DefaultWarnPercent)),
            new SettingsKey("context.handoffPercent", Live: false, Json(ContextSettings.DefaultHandoffPercent)),
            new SettingsKey("context.maxHandoffs", Live: false, Json(ContextSettings.DefaultMaxHandoffs)),
            new SettingsKey("context.modelMeter", Live: false, Json(false)),
            new SettingsKey("context.archive", Live: false, Json(false)),
            new SettingsKey("handoff.testCommands", Live: true, Json(HandoffSettings.DefaultTestCommands)),
            new SettingsKey("editor.variable", Live: true, Json(EditorSettings.DefaultVariable)),
            new SettingsKey("agents.routing.policy", Live: false, Json(RoutingSettings.DefaultPolicy)),
            new SettingsKey("agents.claude.interactive", Live: false, Json(ClaudeRunnerSettings.DefaultInteractive)),
            new SettingsKey("agents.claude.idleMinutes", Live: false, Json(ClaudeRunnerSettings.DefaultIdleMinutes)),
            new SettingsKey("agents.agy.interactive", Live: false, Json(AgyRunnerSettings.DefaultInteractive)),
            new SettingsKey("agents.agy.idleMinutes", Live: false, Json(AgyRunnerSettings.DefaultIdleMinutes)),
            new SettingsKey("agents.questions.timeoutMinutes", Live: false, Json(QuestionSettings.DefaultTimeoutMinutes)),
            new SettingsKey("agents.questions.maxPerWindow", Live: false, Json(QuestionSettings.DefaultMaxPerWindow)),
            new SettingsKey("tmux.enabled", Live: false, Json(false)),
            new SettingsKey("tmux.statusPane", Live: false, Json(false)),
            new SettingsKey("chat.maxMessageChars", Live: false, Json(ChatSettings.DefaultMaxMessageChars)),
            new SettingsKey("chat.maxMessages", Live: false, Json(ChatSettings.DefaultMaxMessages)),
            new SettingsKey("chat.maxDeliveryMessages", Live: false, Json(ChatSettings.DefaultMaxDeliveryMessages)),
            new SettingsKey("chat.maxWakeRuns", Live: false, Json(ChatSettings.DefaultMaxWakeRuns)),
            new SettingsKey("herdr.enabled", Live: false, Json(true)),
            new SettingsKey("herdr.metadata", Live: false, Json(false)),
            new SettingsKey("herdr.panes", Live: false, Json(false)),
            new SettingsKey("logging.logLevel.default", Live: false, Json(LoggingSettings.Levels[(int)LoggingSettings.DefaultLevel])),
            new SettingsKey("logging.file", Live: false, _None)
        ]);

        return keys;
    }

    private static string Json(int value)
    {
        return JsonSerializer.Serialize(value, CommonJsonContext.Relaxed.Int32);
    }

    private static string Json(int? value)
    {
        return JsonSerializer.Serialize(value, CommonJsonContext.Relaxed.NullableInt32);
    }

    private static string Json(bool value)
    {
        return JsonSerializer.Serialize(value, CommonJsonContext.Relaxed.Boolean);
    }

    private static string Json(bool? value)
    {
        return JsonSerializer.Serialize(value, CommonJsonContext.Relaxed.NullableBoolean);
    }

    private static string Json(double value)
    {
        return JsonSerializer.Serialize(value, CommonJsonContext.Relaxed.Double);
    }

    private static string Json(string? value)
    {
        return JsonText.Quote(value);
    }

    private static string Json(IReadOnlyList<string> value)
    {
        return JsonSerializer.Serialize(value, CommonJsonContext.Relaxed.IReadOnlyListString);
    }

    private sealed record Layer(SettingsLayer Kind, string Path, Settings Settings, JsonElement Raw);
}
