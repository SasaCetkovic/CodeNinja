using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Cli;

internal static class HerdrAppInstallation
{
    // Never use paths supplied by the on-disk manifest. Publish the entry point last for Herdr's live reload.
    private static readonly string[] _assets = ["codeninja.svg", "mod.json", "bridge.js", "main.js"];
    private const string _Format = "codeninja-herdr-app-v1";
    private const int _MaxBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions _json = new(JsonText.Relaxed) { WriteIndented = true };

    internal static void Apply(string home, bool uninstall)
    {
        home = HerdrPanelBridge.UnlinkedAppHome(home);
        var mods = Path.Combine(home, "mods");
        var mod = Path.Combine(mods, "codeninja");
        var manifest = Path.Combine(mod, ".codeninja.json");
        CheckDirectory(mods);
        var hadDirectory = CheckDirectory(mod);
        var before = Read(manifest);
        var previous = PreviousInstallation(manifest, before, hadDirectory);
        if (uninstall && previous is null) return;

        var hashes = new JsonObject();
        var next = new JsonObject { ["format"] = _Format, ["files"] = hashes };
        var changes = new List<Change>();
        // Preflight every target before publishing anything. Never adopt a pre-existing launcher or mod, even if identical.
        foreach (var name in _assets)
        {
            var path = Path.Combine(mod, name);
            var current = Read(path);
            if (current is not null && previous?["files"]?[name]?.GetValue<string>() != Digest(current))
            {
                throw new IOException($"Refusing to change a modified or unmanaged file: {path}");
            }

            var asset = uninstall ? null : Asset(name);
            if (asset is not null) hashes[name] = Digest(asset);
            changes.Add(new Change(path, current, asset));
        }

        var program = Launcher(Path.Combine(home, "programs.json"), previous, uninstall ? null : next);
        if (program is not null) changes.Add(program);
        changes.Add(new Change(manifest, before, uninstall ? null : Encode(next)));

        if (!hadDirectory) Directory.CreateDirectory(mod);
        try
        {
            Commit(changes);
        }
        finally
        {
            // Herdr or the user may have added other files. Do not remove them, even on uninstall.
            if ((uninstall || !hadDirectory) && CheckDirectory(mod) && !Directory.EnumerateFileSystemEntries(mod).Any()) Directory.Delete(mod);
        }
    }

    private static JsonObject? PreviousInstallation(string path, byte[]? before, bool hadDirectory)
    {
        if (before is null)
        {
            // Herdr generates editor support in the mod folder. Preserve it across uninstall/reinstall.
            var mod = Path.GetDirectoryName(path)!;
            if (hadDirectory && Directory.EnumerateFileSystemEntries(mod).Any(file =>
                Path.GetFileName(file) is not ("gpui-kit.d.ts" or "jsconfig.json") || TurnNode.Inspect(file) is not { Regular: true }))
            {
                throw new IOException($"Refusing to change an unmanaged mod: {mod}");
            }

            return null;
        }

        var previous = Parse(before, path);
        if (previous["format"]?.GetValue<string>() != _Format || previous["files"] is not JsonObject || previous["program"] is not JsonObject)
        {
            throw new IOException($"Unrecognized installation manifest: {path}");
        }

        return previous;
    }

    private static Change? Launcher(string path, JsonObject? previous, JsonObject? next)
    {
        var before = Read(path);
        var root = before is null ? new JsonObject() : Parse(before, path);
        var hasTable = root.TryGetPropertyValue("programs", out var node);
        if (hasTable && node is not JsonObject) throw new IOException("Expected a 'programs' object in programs.json.");
        var table = node as JsonObject ?? new JsonObject();
        // Herdr looks up launcher keys case-insensitively. Uninstall only removes our exact key.
        if (next is not null && table.Any(entry => entry.Key != "codeninja" && entry.Key.Equals("codeninja", StringComparison.OrdinalIgnoreCase)))
        {
            throw new IOException("A differently cased 'codeninja' entry already exists in programs.json.");
        }

        var exists = table.TryGetPropertyValue("codeninja", out var current);
        // Only the launch arguments are user-configurable. Keep the shipped default in the
        // manifest so uninstall still protects a customized command, even after an update.
        var managed = previous?["program"]?.DeepClone().AsObject();
        if (next is not null && managed is not null && current is JsonObject launcher && launcher["run"] is JsonArray { Count: > 0 } run &&
            run.All(arg => arg is JsonValue value && value.TryGetValue<string>(out _)) && !string.IsNullOrWhiteSpace(run[0]!.GetValue<string>()))
        {
            managed["run"] = run.DeepClone();
        }
        if (exists && (managed is null || !JsonNode.DeepEquals(managed, current)))
        {
            throw new IOException("Refusing to change a modified or unmanaged 'codeninja' entry in programs.json.");
        }

        var createdFile = previous?["createdFile"]?.GetValue<bool>() ?? before is null;
        var createdTable = previous?["createdTable"]?.GetValue<bool>() ?? !hasTable;
        if (next is null)
        {
            if (!table.Remove("codeninja")) return null;
            if (createdTable && table.Count == 0) root.Remove("programs");
            return new Change(path, before, createdFile && root.Count == 0 ? null : Encode(root));
        }

        var entry = new JsonObject
        {
            ["name"] = "CodeNinja",
            ["icon"] = "mods/codeninja/codeninja.svg",
            ["tint"] = false,
            ["tile"] = "#151b28",
            ["run"] = new JsonArray("codeninja")
        };
        next["createdFile"] = createdFile;
        next["createdTable"] = createdTable;
        next["program"] = entry.DeepClone();
        if (exists && managed?["run"] is JsonArray configured) entry["run"] = configured.DeepClone();
        if (JsonNode.DeepEquals(current, entry)) return null;
        if (!hasTable) root.Add("programs", table);
        table["codeninja"] = entry;
        return new Change(path, before, Encode(root));
    }

    private static JsonObject Parse(byte[] bytes, string path)
    {
        try
        {
            return JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
                ?? throw new JsonException("Expected a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new IOException($"Cannot merge {path}: {ex.Message}", ex);
        }
    }

    private static byte[] Encode(JsonObject value)
    {
        var bytes = AtomicFile.Utf8NoBom.GetBytes(value.ToJsonString(_json) + "\n");
        return bytes.Length <= _MaxBytes ? bytes : throw new IOException("Herdr App JSON is too large to merge.");
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] Asset(string name)
    {
        using var resource = typeof(HerdrAppInstallation).Assembly.GetManifestResourceStream("CodeNinja.HerdrApp." + name)
            ?? throw new IOException($"Missing embedded Herdr App asset: {name}");
        var bytes = new byte[resource.Length];
        resource.ReadExactly(bytes);
        return bytes;
    }

    private static bool CheckDirectory(string path) => TurnNode.Inspect(path) switch
    {
        null => false,
        { Directory: true } => true,
        _ => throw new IOException($"Expected a directory, not a link or file: {path}")
    };

    private static byte[]? Read(string path)
    {
        if (TurnNode.Inspect(path) is not { } entry) return null;
        if (!entry.Regular || entry.Size is 0 or > _MaxBytes) throw new IOException($"Not a regular, nonempty file under 4 MiB: {path}");
        return HerdrPanelBridge.ReadFile(Path.GetDirectoryName(path)!, Path.GetFileName(path), entry);
    }

    private sealed record Change(string Path, byte[]? Before, byte[]? After);

    private static void Commit(List<Change> changes)
    {
        var applied = new Stack<Change>();
        try
        {
            foreach (var change in changes)
            {
                if (change.Before.AsSpan().SequenceEqual(change.After)) continue;
                Publish(change.Path, change.Before, change.After);
                applied.Push(change);
            }
        }
        catch
        {
            foreach (var change in applied)
            {
                // Best-effort rollback, never over a concurrent edit.
                try { Publish(change.Path, change.After, change.Before); }
                catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex)) { }
            }

            throw;
        }
    }

    private static void Publish(string path, byte[]? expected, byte[]? content)
    {
        var directory = HerdrPanelBridge.UnlinkedAppHome(Path.GetDirectoryName(path)!);
        var temp = AtomicFile.TempPathBeside(path);
        try
        {
            if (content is not null) AtomicFile.WriteNew(temp, content, ownerOnly: true);
            if (ProjectTrust.Canonical(directory) != directory || !Read(path).AsSpan().SequenceEqual(expected))
            {
                throw new IOException($"File changed during installation: {path}");
            }

            if (content is null) File.Delete(path);
            else if (expected is not null) AtomicFile.Replace(temp, path);
            else if (!AtomicFile.PublishNew(temp, path)) throw new IOException($"File appeared during installation: {path}");
        }
        finally
        {
            if (content is not null && ProjectTrust.Canonical(directory) == directory) AtomicFile.TryDelete(temp);
        }
    }
}
