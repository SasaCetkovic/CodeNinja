using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Lsp;

public static class LspUri
{
    public static string FromPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path).Replace('\\', '/');
        if (!full.StartsWith('/'))
        {
            full = "/" + full;
        }

        var uri = new StringBuilder("file://", full.Length + 16);
        foreach (var b in Encoding.UTF8.GetBytes(full))
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '/' or ':')
            {
                uri.Append(c);
            }
            else
            {
                uri.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return uri.ToString();
    }

    // csharp-ls 0.22 returns the display spelling (literal spaces and Unicode), but looks up calls by
    // the escaped document URI. Only repair an exact display-form match for the requested file.
    internal static JsonElement CallHierarchyItem(string serverId, JsonElement item, string documentUri)
    {
        if (serverId != "csharp" || item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String || uri.ValueEquals(documentUri) ||
            !Uri.TryCreate(documentUri, UriKind.Absolute, out var document) || !document.IsFile || !uri.ValueEquals(document.ToString()))
        {
            return item;
        }

        var copy = JsonObject.Create(item)!;
        copy["uri"] = documentUri;

        return JsonValues.FromNode(copy);
    }

    public static string? ToPath(string? uri)
    {
        if (string.IsNullOrEmpty(uri) || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(parsed.LocalPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
