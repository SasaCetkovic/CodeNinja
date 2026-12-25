using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Config;

/// <summary>
///     One key <c>/config</c> can show and change. <c>Live</c> keys apply to the running session at once; the others from
///     the next start, among them <c>context.handoffPercent</c> and <c>context.maxHandoffs</c>, which only one-shot runs
///     read. <c>Default</c> is the built-in value as shown (<c>(none)</c> when there is none). <c>Joined</c> lists
///     (<c>search.sensitiveFiles</c>) join across layers, so no layer overrides another's.
/// </summary>
public sealed record SettingsKey(string Name, bool Live, string Default, bool Joined = false)
{
    internal string[] Path { get; } = Name.Split('.');
}

/// <summary>A key's effective value as shown, and the highest layer that sets it.</summary>
public sealed record SettingsValue(SettingsKey Key, string Value, SettingsLayer Source);

/// <summary>
///     A key's value in one settings file. <c>Ignored</c> marks a project layer's <c>jev.*enabled: true</c> and
///     <c>logging.*</c>, which the loader drops because only user settings can turn Jev on or set the operator log.
/// </summary>
public sealed record SettingsLayerValue(SettingsLayer Layer, string Path, string Value, bool Ignored);

/// <summary>A key and its value as shown, already merged over the defaults.</summary>
public sealed record SettingsKeyValue(SettingsKey Key, string Value);

/// <summary>A key's value in each file that sets it, lowest layer first, and its effective value.</summary>
public sealed record SettingsKeyLayers(IReadOnlyList<SettingsLayerValue> Layers, SettingsValue Effective);

/// <summary>
///     A saved <c>/config</c> change: the file, the value written (null for an unset), the path of a higher layer whose value
///     still applies, and the settings now in effect (defaults, user, project and local merged), or null when another layer
///     cannot be read.
/// </summary>
public sealed record SettingsChange(
    SettingsKey Key,
    string Path,
    string? Value,
    string? OverriddenBy,
    Settings? Effective);

/// <summary>
///     Reads and changes the keys of <see cref="Catalog" /> in the CodeNinja settings files (<c>/config</c>): the user file
///     (<see cref="SettingsLoader.ResolveUserConfigPath" />) and the project and local files. Each layer prefers
///     <c>.jsonc</c> over <c>.json</c>. A change keeps every other key and matches names ignoring case as the loader does.
///     Commented files are patched in place; otherwise the editor writes indented JSON with a trailing newline. The new content must pass
///     <see cref="SettingsLoader.LoadAndValidateSettingsFile" /> before a temporary file in the target folder is renamed over
///     the target, so a failure leaves the file as it was. A target that already fails validation is never written.
///     <c>profiles</c>, <c>providers</c>, <c>mcp.servers</c>, the hook event lists and <c>jev.apiKey</c> are not in the catalog, and
///     <c>.claude</c> files are never written. <c>mcp.servers</c> entries are listed, added and removed whole, under the same
///     file rules, by the members in <c>SettingsEditorMcp.cs</c> (<c>codeninja mcp</c> and <c>/mcp</c>).
/// </summary>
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

    public SettingsEditor(string projectRoot, string? xdgConfigHomeOverride = null, string? userHomeOverride = null)
    {
        _projectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        _xdgConfigHomeOverride = xdgConfigHomeOverride;
        _userHomeOverride = userHomeOverride;
    }

    /// <summary>The configurable keys, in display order.</summary>
    public static IReadOnlyList<SettingsKey> Catalog { get; } = BuildCatalog();

    /// <summary>The catalog key named <paramref name="name" />, ignoring case; null when there is none.</summary>
    public static SettingsKey? Find(string name)
    {
        return Catalog.FirstOrDefault(key => string.Equals(key.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The settings file of <paramref name="layer" />; there is none for <see cref="SettingsLayer.Default" />.</summary>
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

    /// <summary>The defaults with the user, project and local files merged over them, as the next start loads them.</summary>
    /// <exception cref="SettingsEditException">A file cannot be read or fails validation.</exception>
    public Settings Effective()
    {
        return Merge(ReadLayers());
    }

    /// <summary>Every catalog key with its effective value and source.</summary>
    /// <exception cref="SettingsEditException">A file cannot be read or fails validation.</exception>
    public IReadOnlyList<SettingsValue> List()
    {
        var layers = ReadLayers();
        var merged = Merged(Merge(layers));

        return Catalog.Select(key => new SettingsValue(key, EffectiveText(merged, key), Source(layers, key))).ToArray();
    }

    /// <summary>The value of every catalog key in <paramref name="settings" />, already merged over the defaults.</summary>
    public static IReadOnlyList<SettingsKeyValue> Values(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var merged = Merged(settings);

        return Catalog.Select(key => new SettingsKeyValue(key, EffectiveText(merged, key))).ToArray();
    }

    /// <summary>The value of <paramref name="key" /> in each file that sets it, lowest layer first, and its effective value.</summary>
    /// <exception cref="SettingsEditException">A file cannot be read or fails validation.</exception>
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

    /// <summary>
    ///     Sets <paramref name="name" /> to <paramref name="valueText" /> in the file of <paramref name="target" />, creating the
    ///     file and its folder when missing. The text is read as a JSON literal; text that is not valid JSON is a string.
    /// </summary>
    /// <exception cref="SettingsEditException">
    ///     The key is unknown, the value is refused or invalid, or the file cannot be
    ///     read or written; the file is unchanged.
    /// </exception>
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
            _ => null
        };
        Write("set", key.Name, path, text, check);

        return Changed(target, key, path, value is null ? "null" : Text(value));
    }

    /// <summary>
    ///     Removes <paramref name="name" /> from the file of <paramref name="target" />, and every parent object it leaves
    ///     empty, so the lower layer or the default applies again.
    /// </summary>
    /// <exception cref="SettingsEditException">
    ///     The key is unknown or not set in that file, or the file cannot be read or
    ///     written; the file is unchanged.
    /// </exception>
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

        Write("unset", key.Name, path, text, null);

        return Changed(target, key, path, null);
    }

    /// <summary>
    ///     The file of <paramref name="target" />. A user path that is not fully qualified (no home or XDG folder to resolve
    ///     against) is refused, as <see cref="UserSettingsFile.Seed" /> skips it, so nothing is written under the working
    ///     folder. <paramref name="subject" />, display-safe, names what is changed in messages.
    /// </summary>
    private string TargetPath(string verb, string subject, SettingsLayer target)
    {
        var path = PathOf(target);

        return Path.IsPathFullyQualified(path)
            ? path
            : throw new SettingsEditException($"cannot {verb} {subject}: no user settings folder");
    }

    private static SettingsEditException NotSet(SettingsKey key, string path)
    {
        return new SettingsEditException($"cannot unset {key.Name}: not set in '{DisplayText.Safe(path)}'");
    }

    /// <summary>The catalog key named <paramref name="name" />, ignoring case.</summary>
    /// <exception cref="SettingsEditException">There is no such key.</exception>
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

    /// <summary>
    ///     The new text of the target: its current content, checked with the loader first, with <paramref name="change" />
    ///     applied. A missing file starts empty. <paramref name="subject" />, display-safe, names what is changed in messages.
    /// </summary>
    private static string Edit(string verb, string subject, string path, string[] keyPath, Action<JsonObject> change)
    {
        string? current = null;
        if (File.Exists(path))
        {
            try
            {
                // One read: the change applies to exactly the text that was validated.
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

    /// <summary>Puts <paramref name="value" /> at the key, creating parents, in place of any same-named key ignoring case.</summary>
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

    /// <summary>Removes the key and then each parent left empty; false when the key is not there.</summary>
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

    /// <summary>
    ///     Writes <paramref name="text" /> to a temporary file beside the target (the link's final target when it is a
    ///     symbolic link), validates it with the loader and runs <paramref name="check" />, then renames it over the target,
    ///     keeping the target's file mode. On any failure the temporary file, and a folder this call created, are removed.
    ///     <paramref name="subject" />, display-safe, names what is changed in messages.
    /// </summary>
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

    /// <summary>
    ///     <c>defaultProfile</c> must name, ignoring case, a <c>main</c> profile defined in the target file or a layer below
    ///     it, so a user setting never depends on one project's profiles.
    /// </summary>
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

    /// <summary>Check only profiles known at this layer. A higher layer may supply the default or all the profiles.</summary>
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

    /// <summary>
    ///     The change as saved, with the highest layer above the target that still overrides the key and the settings now in
    ///     effect. Both are left out when a file cannot be read: the change itself is saved by then.
    /// </summary>
    private SettingsChange Changed(SettingsLayer target, SettingsKey key, string path, string? value)
    {
        try
        {
            var layers = ReadLayers();
            var overriddenBy = key.Joined
                ? null
                : layers
                    .Where(layer => layer.Kind > target && SetsValue(layer, key))
                    .Select(layer => layer.Path)
                    .LastOrDefault();

            return new SettingsChange(key, path, value, overriddenBy, Merge(layers));
        }
        catch (SettingsEditException)
        {
            return new SettingsChange(key, path, value, null, null);
        }
    }

    /// <summary>The files that exist up to and including <paramref name="through" />, validated, lowest first.</summary>
    private List<Layer> ReadLayers(SettingsLayer through = SettingsLayer.Local)
    {
        var layers = new List<Layer>();
        foreach (var kind in new[] { SettingsLayer.User, SettingsLayer.Project, SettingsLayer.Local })
        {
            if (kind > through)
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

    /// <summary>
    ///     The loader's merge of the layers over the defaults, with project layers kept from turning Jev on and from setting
    ///     the operator log.
    /// </summary>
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

    /// <summary>The settings as JSON with their camelCase names, without the profiles.</summary>
    private static JsonElement Merged(Settings settings)
    {
        return JsonSerializer.SerializeToElement(settings with { Profiles = null }, SettingsJsonContext.Default.Settings);
    }

    private static string EffectiveText(JsonElement merged, SettingsKey key)
    {
        return Navigate(merged, key.Path) is { ValueKind: not JsonValueKind.Null } value &&
               (key.Name != "tools.maxIterations" || value.GetInt32() > 0)
            ? Text(value)
            : key.Default;
    }

    /// <summary>The highest layer that sets the key in a way the loader keeps; the defaults when none does.</summary>
    private static SettingsLayer Source(IEnumerable<Layer> layers, SettingsKey key)
    {
        return layers.LastOrDefault(layer => SetsValue(layer, key))?.Kind ?? SettingsLayer.Default;
    }

    private static bool SetsValue(Layer layer, SettingsKey key)
    {
        // Zero inherits the lower layer's limit. Keep the raw zero visible in the per-file list.
        return RawValue(layer, key) is { } raw && !IsIgnored(layer.Kind, key, raw) &&
               (key.Name != "tools.maxIterations" || raw.GetInt32() != 0);
    }

    private static JsonElement? RawValue(Layer layer, SettingsKey key)
    {
        return Navigate(layer.Raw, key.Path);
    }

    private static bool IsJevSwitch(SettingsKey key)
    {
        return key.Name.StartsWith("jev.", StringComparison.Ordinal) && key.Name.EndsWith(".enabled", StringComparison.Ordinal);
    }

    /// <summary>A key the loader reads from user settings only, whatever a project layer sets it to: the <c>logging</c> section.</summary>
    private static bool IsUserOnly(SettingsKey key)
    {
        return key.Name.StartsWith("logging.", StringComparison.Ordinal);
    }

    /// <summary>What only user settings can do with a user-only key, as the loader's warning words it.</summary>
    private static string UserOnlyAction(SettingsKey key)
    {
        return key.Name == "logging.file" ? "set the log file" : "set the operator log";
    }

    private static bool IsIgnored(SettingsLayer layer, SettingsKey key, JsonElement value)
    {
        return layer != SettingsLayer.User && (IsJevSwitch(key) && value.ValueKind == JsonValueKind.True || IsUserOnly(key));
    }

    /// <summary>The value at <paramref name="path" />, names matched ignoring case and the last of repeated names winning.</summary>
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
            new("tools.powershell.timeout", Live: false, Json(PowerShellToolSettings.DefaultTimeoutSeconds)),
            new("tools.powershell.readOnlyPrefixes", Live: false, Json(PowerShellToolSettings.DefaultReadOnlyPrefixes)),
            new("tools.read.maxFullChars", Live: false, Json(ReadToolSettings.DefaultMaxFullChars)),
            new("hooks.askDefault", Live: false, Json(hooks.AskDefault)),
            new("hooks.maxStopContinuations", Live: true, Json(hooks.MaxStopContinuations)),
            new("jev.enabled", Live: false, Json(false)),
            new("jev.timeout", Live: false, Json(jev.Timeout)),
            new("jev.preview", Live: false, Json(jev.Preview)),
            new("jev.model", Live: false, Json(jev.Model))
        };

        foreach (var point in new[] { "search.rerank", "subagent.route", "skill.hint", "hook.askBrake", "claude.dialog", "input.escalate", "input.reply" })
        {
            // An unset point is on once Jev is, at DecisionPoint.DefaultThreshold.
            keys.Add(new SettingsKey($"jev.{point}.enabled", Live: false, Json(true)));
            keys.Add(new SettingsKey($"jev.{point}.threshold", Live: false, Json(0.7)));
        }

        keys.AddRange(
        [
            new SettingsKey("mcp.connectTimeout", Live: false, Json(McpSettings.DefaultConnectTimeout)),
            new SettingsKey("codeIntel.repoMapTokens", Live: false, Json(new CodeIntelSettings().RepoMapTokens)),
            new SettingsKey("lsp.timeout", Live: false, Json(LspSettings.DefaultTimeout)),
            new SettingsKey("search.respectIgnore", Live: false, Json(search.RespectIgnore)),
            new SettingsKey("search.sensitiveFiles", Live: false, _None, Joined: true),
            new SettingsKey("claude.hooks", Live: false, Json(claude.Hooks)),
            new SettingsKey("claude.skills", Live: false, Json(claude.Skills)),
            new SettingsKey("claude.agents", Live: false, Json(claude.Agents)),
            new SettingsKey("context.warnPercent", Live: true, Json(ContextSettings.DefaultWarnPercent)),
            new SettingsKey("context.handoffPercent", Live: false, Json(ContextSettings.DefaultHandoffPercent)),
            new SettingsKey("context.maxHandoffs", Live: false, Json(ContextSettings.DefaultMaxHandoffs)),
            new SettingsKey("handoff.testCommands", Live: true, Json(HandoffSettings.DefaultTestCommands)),
            new SettingsKey("editor.variable", Live: true, Json(EditorSettings.DefaultVariable)),
            new SettingsKey("agents.routing.policy", Live: false, Json(RoutingSettings.DefaultPolicy)),
            new SettingsKey("agents.claude.interactive", Live: false, Json(ClaudeRunnerSettings.DefaultInteractive)),
            new SettingsKey("agents.claude.idleMinutes", Live: false, Json(ClaudeRunnerSettings.DefaultIdleMinutes)),
            new SettingsKey("agents.questions.timeoutMinutes", Live: false, Json(QuestionSettings.DefaultTimeoutMinutes)),
            new SettingsKey("agents.questions.maxPerWindow", Live: false, Json(QuestionSettings.DefaultMaxPerWindow)),
            new SettingsKey("tmux.enabled", Live: false, Json(false)),
            new SettingsKey("tmux.statusPane", Live: false, Json(false)),
            new SettingsKey("chat.maxMessageChars", Live: false, Json(ChatSettings.DefaultMaxMessageChars)),
            new SettingsKey("chat.maxMessages", Live: false, Json(ChatSettings.DefaultMaxMessages)),
            new SettingsKey("chat.maxDeliveryMessages", Live: false, Json(ChatSettings.DefaultMaxDeliveryMessages)),
            new SettingsKey("chat.maxWakeRuns", Live: false, Json(ChatSettings.DefaultMaxWakeRuns)),
            new SettingsKey("herdr.enabled", Live: false, Json(true)),
            new SettingsKey("logging.logLevel.default", Live: false, Json(LoggingSettings.Levels[(int)LoggingSettings.DefaultLevel])),
            new SettingsKey("logging.file", Live: false, _None)
        ]);

        return keys;
    }

    // One overload per default type, each naming a compile-time generated metadata property on CommonJsonContext.Relaxed.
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
