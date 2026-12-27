using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests;

/// <summary>
/// What a session wrote to its sessions folder, read the way a user would find it: the session files (no diagnostics
/// logs, no child files), their lines, the recorded transcript and events. Pass the owning REPL only when
/// a test needs the active transcript before disposal.
/// </summary>
internal static class SessionFiles
{
    /// <summary>The folder's session files, newest first; empty when the folder does not exist.</summary>
    public static IReadOnlyList<string> All(string folder) =>
        SessionStore.ListRecent(folder, null, int.MaxValue).Select(f => f.FilePath).ToList();

    /// <summary>The folder's only session file.</summary>
    public static string Single(string folder) => Assert.Single(All(folder));

    /// <summary>The folder's most recently written session file.</summary>
    public static string Latest(string folder) =>
        SessionStore.FindLatest(folder, null) ?? throw new FileNotFoundException($"no session file in {folder}");

    /// <summary>The session id a session file is named after.</summary>
    public static string IdOf(string path) => Path.GetFileNameWithoutExtension(path);

    /// <summary>Every line of the file, parsed.</summary>
    public static IReadOnlyList<JsonElement> Lines(string path) => Parse(LockedFile.Read(path));

    public static IReadOnlyList<JsonElement> Lines(string path, Repl owner) => Parse(LockedFile.Read(path, owner));

    private static IReadOnlyList<JsonElement> Parse(string content) =>
        content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line =>
            {
                using var document = JsonDocument.Parse(line);
                return document.RootElement.Clone();
            })
            .ToList();

    /// <summary>The messages the file records, in order.</summary>
    public static IReadOnlyList<ChatMessage> Transcript(string path) => Messages(Lines(path));

    public static IReadOnlyList<ChatMessage> Transcript(string path, Repl owner) => Messages(Lines(path, owner));

    private static IReadOnlyList<ChatMessage> Messages(IReadOnlyList<JsonElement> lines) =>
        lines.Where(line => line.GetProperty("t").GetString() == "msg")
            .Select(line => line.GetProperty("msg").Deserialize<ChatMessage>(AIJsonUtilities.DefaultOptions)!)
            .ToList();

    /// <summary>The file's event lines, or only those of <paramref name="kind"/>.</summary>
    public static IReadOnlyList<JsonElement> Events(string path, string? kind = null) => OfKind(Lines(path), kind);

    public static IReadOnlyList<JsonElement> Events(string path, Repl owner, string? kind = null) => OfKind(Lines(path, owner), kind);

    private static IReadOnlyList<JsonElement> OfKind(IReadOnlyList<JsonElement> lines, string? kind) =>
        lines.Where(line => line.GetProperty("t").GetString() == "event"
                && (kind is null || line.GetProperty("kind").GetString() == kind))
            .ToList();
}
