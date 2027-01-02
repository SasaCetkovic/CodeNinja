using System.Globalization;
using System.Text.Json.Nodes;
using CodeNinja.Session;

namespace CodeNinja.Cli;

// Both the live panel and the standalone query use only file names and dates, never transcript contents.
internal static class HerdrAppSessions
{
    internal static IReadOnlyList<SessionFileInfo> Recent(string folder, string? activeId = null)
    {
        try
        {
            var directory = new DirectoryInfo(folder);
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return [];

            return FilterRecent(SessionStore.ListRecent(folder, activeId, int.MaxValue));
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            return [];
        }
    }

    // Apply the limit after skipping links, noncanonical GUIDs and files removed since listing.
    internal static IReadOnlyList<SessionFileInfo> FilterRecent(IEnumerable<SessionFileInfo> files) => files.Where(IsAvailable).Take(10).ToArray();

    private static bool IsAvailable(SessionFileInfo file)
    {
        if (!Guid.TryParse(file.SessionId, out var guid) || guid.ToString() != file.SessionId) return false;

        try
        {
            return (File.GetAttributes(file.FilePath) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal static JsonArray ToJson(IReadOnlyList<SessionFileInfo> files)
    {
        var sessions = new JsonArray();
        foreach (var file in files)
        {
            sessions.Add((JsonNode)new JsonObject { ["id"] = file.SessionId, ["modified"] = file.LastWriteUtc.ToString("O", CultureInfo.InvariantCulture) });
        }
        return sessions;
    }
}
