using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Cli;

// The window lists terminals but not mod panes. Core holds the shared layout, not this
// window's selection. Never use a default pane or write the layout document ourselves.
internal static class HerdrAppChat
{
    private sealed record Parent(string Space, string Tab, string Pane);
    private sealed record Layout(HashSet<string> Ids, HashSet<string> TabPanes, bool HasChat);

    internal static async Task<bool> OpenAsync(string home, string terminal, string hc, CancellationToken cancellationToken)
    {
        HcConnection? core = null;
        try
        {
            if (cancellationToken.IsCancellationRequested || !Path.IsPathFullyQualified(hc)) return false;
            var path = Path.Combine(HerdrPanelBridge.UnlinkedAppHome(home), "herdr-app.sock");
            if (TurnNode.Inspect(path) is not { } socket || new FileInfo(path).LinkTarget is not null) return false;

            // Start one pinned reader only after finding the parent in a running local window.
            return await OpenAsync(
                terminal,
                (request, token) => ExchangeAsync(path, socket, request, token),
                token => (core ??= new HcConnection(hc)).CallAsync("doc.get", new JsonObject { ["name"] = "herdr-app" }, token),
                cancellationToken);
        }
        catch (Exception ex) when (HerdrCorePanes.ExpectedFailure(ex)) { return false; }
        finally { core?.Dispose(); }
    }

    private static async Task<JsonElement> ExchangeAsync(string path, TurnNode expected, JsonObject request, CancellationToken token)
    {
        // Herdr serves one JSON line per connection. Don't follow a replacement window
        // between checking a terminal and sending a command about its pane.
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token);
        if (TurnNode.Inspect(path) != expected) throw new IOException();
        using var stream = new NetworkStream(socket);
        var line = JsonSerializer.Serialize(request, CommonJsonContext.Relaxed.JsonObject) + "\n";
        await stream.WriteAsync(AtomicFile.Utf8NoBom.GetBytes(line), token);
        return await HcConnection.ReadReplyAsync(stream, token);
    }

    internal static async Task<bool> OpenAsync(string terminal, Func<JsonObject, CancellationToken, Task<JsonElement>> window, Func<CancellationToken, Task<JsonElement?>> readDocument, CancellationToken cancellationToken)
    {
        if (!Repl.ValidCoreId(terminal)) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var token = timeout.Token;
        async Task<JsonElement> Ask(JsonObject request)
        {
            token.ThrowIfCancellationRequested();
            var reply = await window(request, token);
            return reply.TryGetProperty("error", out _) ? throw new IOException() : reply;
        }

        var opened = false;
        try
        {
            Parent? parent = null;
            Layout? layout = null;
            // A just-started terminal can precede both the window's launch reply and its
            // asynchronous document flush. Retry missing registrations, not conflicts.
            for (var attempt = 0; attempt < 6 && layout is null; attempt++)
            {
                if (attempt != 0) await Task.Delay(150, token);
                parent ??= FindParent(await Ask(new JsonObject { ["ls"] = true }), terminal);
                if (parent is not null) layout = Inspect(await readDocument(token), parent, terminal);
            }
            if (parent is null || layout is null) return false;
            if (layout.HasChat) return true;
            if (FindParent(await Ask(new JsonObject { ["ls"] = true }), terminal) != parent) return false;

            var before = Focus(await Ask(new JsonObject { ["status"] = true }), parent);
            // Splitting selects the mod. Restoring a sibling with pane.focus would also
            // discard its terminal.show swap, which isn't visible in the control API.
            if (before is not null && before != parent.Pane && layout.TabPanes.Contains(before)) return false;
            var split = await Ask(new JsonObject
            {
                ["do"] = "pane.split",
                ["args"] = new JsonObject
                {
                    ["pane"] = parent.Pane, ["direction"] = "down", ["mod"] = "codeninja",
                    ["props"] = new JsonObject { ["chatFor"] = terminal }
                }
            });
            var created = split.GetProperty("pane").GetString();
            if (!LocalId(created) || layout.Ids.Contains(created!)) return false;
            opened = true;

            // Split selects its new mod within the target tab. pane.focus also selects a
            // space and tab, so never call it across tabs or after the user moved on.
            if (before == parent.Pane && Focus(await Ask(new JsonObject { ["status"] = true }), parent) == created)
                await Ask(new JsonObject { ["do"] = "pane.focus", ["args"] = new JsonObject { ["pane"] = before } });
        }
        catch (Exception ex) when (HerdrCorePanes.ExpectedFailure(ex))
        {
            // A lost reply can still mean success. Never retry a mutation or close a pane.
        }
        return opened;
    }

    private static string? Focus(JsonElement status, Parent parent) =>
        status.GetProperty("space").GetString() == parent.Space && status.GetProperty("tab").GetString() == parent.Tab &&
        (!status.TryGetProperty("overlays", out var overlays) || overlays.GetArrayLength() == 0)
            ? status.GetProperty("focused_pane").GetString() : null;

    private static Parent? FindParent(JsonElement listing, string terminal)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        Parent? found = null;
        foreach (var (space, tab, data, local) in Tabs(listing, ids, fromWindow: true))
        {
            foreach (var item in data.GetProperty("terminals").EnumerateArray())
            {
                var pane = UniqueId(item, ids, "pane");
                if (item.GetProperty("terminal").GetString() != terminal) continue;
                if (!local || found is not null || !LocalId(space) || !LocalId(tab) || !LocalId(pane)) throw new JsonException();
                found = new Parent(space, tab, pane);
            }
        }
        return found;
    }

    private static Layout? Inspect(JsonElement? result, Parent parent, string terminal)
    {
        if (result is null) return null;
        var document = result.Value.GetProperty("value");
        if (document.ValueKind == JsonValueKind.Null) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var panes = new HashSet<string>(StringComparer.Ordinal);
        var hasChat = false;
        foreach (var (space, tab, data, local) in Tabs(document, ids, fromWindow: false))
        {
            var sameTab = local && space == parent.Space && tab == parent.Tab;
            foreach (var (id, content) in Blocks(data.GetProperty("root"), ids, tab))
            {
                var matches = content.TryGetProperty("terminal", out var address) && address.GetString() == terminal;
                if (matches != (id == parent.Pane) || matches && !sameTab) throw new JsonException();
                if (!sameTab) continue;
                if (LocalId(id)) panes.Add(id);
                hasChat |= IsChat(content, terminal);
            }
        }
        return panes.Contains(parent.Pane) ? new Layout(ids, panes, hasChat) : null;
    }

    private static IEnumerable<(string Space, string Tab, JsonElement Data, bool Local)> Tabs(JsonElement source, HashSet<string> ids, bool fromWindow)
    {
        foreach (var space in source.GetProperty("spaces").EnumerateArray())
        {
            // ls explicitly marks local spaces with null. A local doc.get omits the field.
            var local = space.TryGetProperty("machine", out var machine) ? machine.ValueKind == JsonValueKind.Null : !fromWindow;
            var id = UniqueId(space, ids);
            foreach (var tab in space.GetProperty("tabs").EnumerateArray())
                yield return (id, UniqueId(tab, ids), tab, local);
        }
    }

    // Only descend the layout tree. Header mods, arbitrary props and floating decorations
    // aren't panes, even if they contain objects that look like terminal or mod blocks.
    private static IEnumerable<(string Id, JsonElement Content)> Blocks(JsonElement node, HashSet<string> ids, string? tabId = null)
    {
        var type = node.GetProperty("type").GetString();
        if (type == "block")
        {
            yield return (UniqueId(node, ids), node.GetProperty("content"));
            yield break;
        }
        if (type is not ("row" or "column" or "stack")) throw new JsonException();
        // Herdr uses the tab id for its root container.
        if (tabId is null || node.GetProperty("id").GetString() != tabId) UniqueId(node, ids);
        foreach (var child in node.GetProperty("children").EnumerateArray())
            foreach (var block in Blocks(child, ids)) yield return block;
    }

    private static bool IsChat(JsonElement content, string terminal) =>
        content.TryGetProperty("mod", out var mod) && mod.GetString() == "codeninja" &&
        (!content.TryGetProperty("props", out var props) || props.ValueKind == JsonValueKind.Null ||
         !props.TryGetProperty("chatFor", out var target) || target.GetString() is not { } id || id == terminal);

    private static string UniqueId(JsonElement item, HashSet<string> ids, string key = "id")
    {
        var id = item.GetProperty(key).GetString();
        return !string.IsNullOrWhiteSpace(id) && ids.Add(id) ? id : throw new JsonException();
    }

    private static bool LocalId(string? id) => id is { Length: > 0 and <= 128 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':');

}
