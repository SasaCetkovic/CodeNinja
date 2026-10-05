using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
/// Header line of a session file (AD-14).
/// </summary>
public sealed record SessionHeader(string SessionId, string Cwd, string Profile, PrefixHashes Prefix,
    string? ParentId = null, string? SpawnCallId = null);

/// <summary>
/// A session file found by <see cref="SessionStore.ListRecent"/>: its id (the file name), path and last-write time (UTC).
/// </summary>
public sealed record SessionFileInfo(string SessionId, string FilePath, DateTime LastWriteUtc);

/// <summary>
/// A session file as loaded for resume: its header, its committed units, and the latest profile name and
/// prefix hashes (header values overridden by later <c>profile</c>/<c>prefix</c> events), the latest
/// recorded <c>mode</c> event's mode (null when there is none), and the <c>/diff</c> baseline tree id: the first
/// <c>baseline</c> event's <c>tree</c> that is 40 or 64 lowercase hex characters (null when there is none).
/// </summary>
public sealed record LoadedSession(
    string FilePath,
    SessionHeader Header,
    IReadOnlyList<ExchangeUnit> Units,
    string ProfileName,
    PrefixHashes Prefix,
    string? Mode = null,
    string? BaselineTree = null);

/// <summary>
/// The session file is locked by another process or store.
/// </summary>
public sealed class SessionInUseException(string path, Exception inner)
    : IOException($"session in use: {path}", inner)
{
    public string FilePath { get; } = path;
}

/// <summary>
/// The session file cannot be loaded (an unparseable or inconsistent line before the tail).
/// </summary>
public sealed class SessionCorruptException(string path, int lineNumber, string reason)
    : Exception($"session file corrupt: {path}: line {lineNumber}: {reason}")
{
    public string FilePath { get; } = path;
    public int LineNumber { get; } = lineNumber;
}

/// <summary>
/// The JSONL session store (AD-14): <c>&lt;folder&gt;/&lt;sessionId&gt;.jsonl</c>, one envelope per line
/// <c>{"t":"header"|"msg"|"event","ts":…}</c>. Each exchange unit is one buffered write followed by a flush.
/// The file is created lazily on the first unit or event and stays open with an exclusive lock
/// (<see cref="FileShare.None"/>, flock on Unix) until disposed. A new session's <c>/diff</c> baseline (FR22) is
/// written as a <c>{"t":"event","kind":"baseline","tree":"&lt;id&gt;"}</c> line right after the header, in the same
/// buffered write that creates the file, and never later.
/// </summary>
public sealed class SessionStore : IDisposable
{
    public const string Schema = "codeninja.session";
    public const int Version = 1;

    private static readonly JsonSerializerOptions MessageOptions = AIJsonUtilities.DefaultOptions;

    private readonly Func<SessionHeader>? _headerFactory;
    private readonly object _lock = new();
    private FileStream? _stream;
    private bool _disposed;

    public string FilePath { get; }
    public string SessionId { get; }

    /// <summary>
    /// The session's <c>/diff</c> baseline tree id: the one given to <see cref="Create"/> or <see cref="SetBaselineTree"/>,
    /// or the one <see cref="Open"/> loaded from the file; null when the session has none.
    /// </summary>
    public string? BaselineTree { get; private set; }

    /// <summary>
    /// Whether the file exists and is held by this store.
    /// </summary>
    public bool IsCreated
    {
        get { lock (_lock) { return _stream != null; } }
    }

    private SessionStore(string filePath, string sessionId, Func<SessionHeader>? headerFactory, FileStream? stream,
        string? baselineTree)
    {
        FilePath = filePath;
        SessionId = sessionId;
        _headerFactory = headerFactory;
        _stream = stream;
        BaselineTree = baselineTree;
    }

    public static string PathFor(string folder, string sessionId) => Path.Combine(folder, sessionId + ".jsonl");

    /// <summary>
    /// A store for a new session. Nothing touches the disk until the first unit or event; the header is built
    /// by <paramref name="headerFactory"/> at that moment.
    /// </summary>
    /// <param name="baselineTree">The session's <c>/diff</c> baseline tree id (40 or 64 lowercase hex characters), written
    /// as a <c>baseline</c> event right after the header when the file is created; null for none.</param>
    /// <exception cref="ArgumentException"><paramref name="baselineTree"/> is not a tree id.</exception>
    public static SessionStore Create(string folder, string sessionId, Func<SessionHeader> headerFactory,
        string? baselineTree = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(headerFactory);
        if (baselineTree != null && !IsTreeId(baselineTree))
        {
            throw new ArgumentException("The baseline tree id must be 40 or 64 lowercase hex characters.", nameof(baselineTree));
        }
        return new SessionStore(PathFor(folder, sessionId), sessionId, headerFactory, stream: null, baselineTree);
    }

    /// <summary>
    /// Supplies a new session's <c>/diff</c> baseline after <see cref="Create"/>, for a start that captures it later; it
    /// is written like one given to <see cref="Create"/>, so it must arrive before the file exists.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="baselineTree"/> is not a tree id.</exception>
    /// <exception cref="InvalidOperationException">The file was already created, or the store was opened from a file.</exception>
    public void SetBaselineTree(string? baselineTree)
    {
        if (baselineTree != null && !IsTreeId(baselineTree))
        {
            throw new ArgumentException("The baseline tree id must be 40 or 64 lowercase hex characters.", nameof(baselineTree));
        }
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stream != null || _headerFactory == null)
            {
                throw new InvalidOperationException("The baseline can only be set before the session file is created.");
            }
            BaselineTree = baselineTree;
        }
    }

    /// <summary>
    /// Locks and loads an existing session file. A torn tail (partial last line, or a trailing assistant message
    /// without all its results) is dropped and the file truncated to the end of the last complete unit.
    /// </summary>
    /// <exception cref="SessionInUseException">The file is locked elsewhere.</exception>
    /// <exception cref="SessionCorruptException">A line before the tail cannot be loaded.</exception>
    public static (SessionStore Store, LoadedSession Session) Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException)
        {
            throw new SessionInUseException(path, ex);
        }

        try
        {
            var loaded = Load(path, stream);
            // The file exists, so this store never writes a header or a baseline line.
            var store = new SessionStore(path, loaded.Header.SessionId, headerFactory: null, stream, loaded.BaselineTree);
            return (store, loaded);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // What File.GetLastWriteTimeUtc reports for a file that does not exist.
    private static readonly DateTime MissingFileTime = DateTime.FromFileTimeUtc(0);

    /// <summary>
    /// The most recently written <c>&lt;uuid&gt;.jsonl</c> in <paramref name="folder"/> (ties broken by the higher id),
    /// excluding diagnostics logs, dotted child files and <paramref name="excludeId"/>; null when there is none.
    /// </summary>
    public static string? FindLatest(string folder, string? excludeId) =>
        ListRecent(folder, excludeId, 1).FirstOrDefault()?.FilePath;

    /// <summary>
    /// Up to <paramref name="max"/> session files of <paramref name="folder"/>, newest first, by <see cref="FindLatest"/>'s
    /// rules; empty when the folder does not exist. No file is opened or locked, and a file deleted while listing is left out.
    /// </summary>
    public static IReadOnlyList<SessionFileInfo> ListRecent(string folder, string? excludeId, int max)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || max <= 0)
        {
            return [];
        }

        return Directory.EnumerateFiles(folder, "*.jsonl")
            .Select(path => (Path: path, Id: Path.GetFileNameWithoutExtension(path)))
            .Where(f => !f.Id.Contains('.') && Guid.TryParse(f.Id, out _))
            .Where(f => excludeId == null || !string.Equals(f.Id, excludeId, StringComparison.OrdinalIgnoreCase))
            .Select(f => new SessionFileInfo(f.Id, f.Path, File.GetLastWriteTimeUtc(f.Path)))
            // A file deleted since it was listed reports the "does not exist" time.
            .Where(f => f.LastWriteUtc != MissingFileTime)
            .OrderByDescending(f => f.LastWriteUtc)
            .ThenByDescending(f => f.SessionId, StringComparer.Ordinal)
            .Take(max)
            .ToList();
    }

    /// <summary>
    /// Writes every message of <paramref name="unit"/> as one buffered write, then flushes.
    /// </summary>
    public void AppendUnit(ExchangeUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        EnsureCreated();
        var buffer = new MemoryStream();
        foreach (var message in unit.Messages)
        {
            WriteLine(buffer, "msg", w =>
            {
                w.WritePropertyName("msg");
                JsonSerializer.Serialize(w, message, MessageOptions);
            });
        }
        Append(buffer);
    }

    /// <summary>Reserve a new child file immediately, refusing to overwrite existing transcripts.</summary>
    public void Initialize() => EnsureCreated();

    public void AppendChildSpawnedEvent(string childId, string spawnCallId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(childId);
        ArgumentException.ThrowIfNullOrWhiteSpace(spawnCallId);
        EnsureCreated();
        var buffer = new MemoryStream();
        WriteLine(buffer, "event", w =>
        {
            w.WriteString("kind", "childSpawned");
            w.WriteString("childId", childId);
            w.WriteString("spawnCallId", spawnCallId);
        });
        Append(buffer);
    }

    public void AppendProfileEvent(string profileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        AppendTransitionEvents(profileName, null);
    }

    /// <summary>
    /// Records the mode announced to the model: <c>{"t":"event","kind":"mode","mode":"&lt;m&gt;"}</c>.
    /// </summary>
    public void AppendModeEvent(string mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mode);
        EnsureCreated();
        var buffer = new MemoryStream();
        WriteLine(buffer, "event", w =>
        {
            w.WriteString("kind", "mode");
            w.WriteString("mode", mode);
        });
        Append(buffer);
    }

    /// <summary>
    /// Records an accepted plan handoff (FR17): <c>{"t":"event","kind":"planAccepted","path":"&lt;project-relative path&gt;"}</c>.
    /// </summary>
    public void AppendPlanAcceptedEvent(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        EnsureCreated();
        var buffer = new MemoryStream();
        WriteLine(buffer, "event", w =>
        {
            w.WriteString("kind", "planAccepted");
            w.WriteString("path", path);
        });
        Append(buffer);
    }

    /// <summary>
    /// Records a handoff (FR27, AD-14): <c>{"t":"event","kind":"handoff","from":"&lt;old id&gt;","to":"&lt;new id&gt;","file":"&lt;project-relative path&gt;"}</c>.
    /// The same line goes into both sessions' files, so the link can be followed from either side.
    /// </summary>
    public void AppendHandoffEvent(string from, string to, string file)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(from);
        ArgumentException.ThrowIfNullOrWhiteSpace(to);
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        EnsureCreated();
        var buffer = new MemoryStream();
        WriteLine(buffer, "event", w =>
        {
            w.WriteString("kind", "handoff");
            w.WriteString("from", from);
            w.WriteString("to", to);
            w.WriteString("file", file);
        });
        Append(buffer);
    }

    public void AppendPrefixEvent(PrefixHashes prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        AppendTransitionEvents(null, prefix);
    }

    /// <summary>
    /// Records a profile/prefix transition as one buffered write: the <c>profile</c> event line (when
    /// <paramref name="profileName"/> is non-null), then the <c>prefix</c> event line (when <paramref name="prefix"/>
    /// is non-null). Either both lines reach the file or neither does. A no-op when both are null.
    /// </summary>
    public void AppendTransitionEvents(string? profileName, PrefixHashes? prefix)
    {
        if (profileName == null && prefix == null)
        {
            return;
        }
        if (profileName != null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        }

        EnsureCreated();
        var buffer = new MemoryStream();
        if (profileName != null)
        {
            WriteLine(buffer, "event", w =>
            {
                w.WriteString("kind", "profile");
                w.WriteString("name", profileName);
            });
        }
        if (prefix != null)
        {
            WriteLine(buffer, "event", w =>
            {
                w.WriteString("kind", "prefix");
                w.WritePropertyName("prefix");
                prefix.ToJson().WriteTo(w);
            });
        }
        Append(buffer);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _stream?.Dispose();
            _stream = null;
        }
    }

    /// <summary>
    /// Creates the file (header first, then the baseline event when there is one) before a unit's lines are stamped, so
    /// timestamps stay in file order.
    /// </summary>
    private void EnsureCreated()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _stream ??= CreateFile();
        }
    }

    private void Append(MemoryStream lines)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stream == null)
            {
                _stream = CreateFile();
            }

            WriteAll(_stream, lines);
        }
    }

    private FileStream CreateFile()
    {
        var header = _headerFactory!();
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        FileStream stream;
        try
        {
            stream = new FileStream(FilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (File.Exists(FilePath))
        {
            throw new SessionInUseException(FilePath, ex);
        }

        try
        {
            var buffer = new MemoryStream();
            WriteLine(buffer, "header", w =>
            {
                w.WriteString("schema", Schema);
                w.WriteNumber("version", Version);
                w.WriteString("sessionId", header.SessionId);
                w.WriteString("cwd", header.Cwd);
                w.WriteString("profile", header.Profile);
                if (header.ParentId is not null) w.WriteString("parentId", header.ParentId);
                if (header.SpawnCallId is not null) w.WriteString("spawnCallId", header.SpawnCallId);
                w.WritePropertyName("prefix");
                header.Prefix.ToJson().WriteTo(w);
            });
            if (BaselineTree is { } tree)
            {
                WriteLine(buffer, "event", w =>
                {
                    w.WriteString("kind", "baseline");
                    w.WriteString("tree", tree);
                });
            }
            WriteAll(stream, buffer);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// One buffered write, then a flush. On failure the file is cut back (best effort) to where the write began,
    /// so a partial write never leaves a broken line in the middle of the file.
    /// </summary>
    private static void WriteAll(FileStream stream, MemoryStream lines)
    {
        long start = stream.Position;
        try
        {
            stream.Write(lines.GetBuffer(), 0, (int)lines.Length);
            stream.Flush();
        }
        catch
        {
            try
            {
                stream.SetLength(start);
                stream.Seek(start, SeekOrigin.Begin);
            }
            catch
            {
                // Best effort: the torn tail is dropped on the next load.
            }
            throw;
        }
    }

    private static void WriteLine(MemoryStream buffer, string type, Action<Utf8JsonWriter> body)
    {
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteString("t", type);
            writer.WriteString("ts", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            body(writer);
            writer.WriteEndObject();
        }
        buffer.WriteByte((byte)'\n');
    }

    private static LoadedSession Load(string path, FileStream stream)
    {
        byte[] bytes;
        using (var memory = new MemoryStream())
        {
            stream.Position = 0;
            stream.CopyTo(memory);
            bytes = memory.ToArray();
        }

        // Split into lines, remembering where each one ends (after its '\n').
        var lines = new List<(int Start, int Length, long End, bool Terminated)>();
        int start = 0;
        while (start < bytes.Length)
        {
            int newline = Array.IndexOf(bytes, (byte)'\n', start);
            if (newline < 0)
            {
                lines.Add((start, bytes.Length - start, bytes.Length, false));
                break;
            }
            lines.Add((start, newline - start, newline + 1, true));
            start = newline + 1;
        }

        int lastContent = lines.FindLastIndex(l => !IsBlank(bytes, l.Start, l.Length));

        SessionHeader? header = null;
        string? profileName = null;
        PrefixHashes? prefix = null;
        string? mode = null;
        string? baselineTree = null;
        var units = new List<ExchangeUnit>();

        long goodEnd = 0;
        ChatMessage? pendingAssistant = null;
        List<ChatMessage>? pendingResults = null;
        HashSet<string>? pendingCalls = null;
        int pendingLine = 0;

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            int lineNumber = i + 1;
            if (IsBlank(bytes, line.Start, line.Length))
            {
                if (pendingAssistant == null) goodEnd = line.End;
                continue;
            }

            bool isTail = i == lastContent;
            JsonDocument doc;
            try
            {
                if (!line.Terminated && isTail)
                {
                    // A line without its '\n' was never completely written.
                    break;
                }
                doc = JsonDocument.Parse(bytes.AsMemory(line.Start, line.Length));
            }
            catch (JsonException)
            {
                if (isTail) break; // torn tail
                throw new SessionCorruptException(path, lineNumber, "unparseable JSON");
            }

            using (doc)
            {
                var root = doc.RootElement;
                string? type = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString()
                    : null;

                if (header == null)
                {
                    if (type != "header")
                    {
                        throw new SessionCorruptException(path, lineNumber, "missing header");
                    }
                    header = ReadHeader(path, lineNumber, root);
                    profileName = header.Profile;
                    prefix = header.Prefix;
                    goodEnd = line.End;
                    continue;
                }

                switch (type)
                {
                    case "event":
                        if (pendingAssistant != null)
                        {
                            throw new SessionCorruptException(path, lineNumber, "event inside an incomplete unit");
                        }
                        ReadEvent(path, lineNumber, root, ref profileName, ref prefix, ref mode, ref baselineTree);
                        goodEnd = line.End;
                        break;

                    case "msg":
                        ChatMessage message;
                        try
                        {
                            message = root.GetProperty("msg").Deserialize<ChatMessage>(MessageOptions)
                                ?? throw new JsonException("null message");
                        }
                        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or NotSupportedException or InvalidOperationException or ArgumentException or FormatException)
                        {
                            throw new SessionCorruptException(path, lineNumber, "unreadable message: " + DisplayText.Safe(ex.Message));
                        }

                        if (message.Role == ChatRole.User)
                        {
                            if (pendingAssistant != null)
                            {
                                throw new SessionCorruptException(path, lineNumber, "user message inside an incomplete unit");
                            }
                            units.Add(new UserExchangeUnit(message));
                            goodEnd = line.End;
                        }
                        else if (message.Role == ChatRole.Assistant)
                        {
                            if (pendingAssistant != null)
                            {
                                throw new SessionCorruptException(path, lineNumber, "assistant message inside an incomplete unit");
                            }
                            var calls = message.Contents.OfType<FunctionCallContent>().Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);
                            if (calls.Count == 0)
                            {
                                units.Add(new AssistantExchangeUnit(message));
                                goodEnd = line.End;
                            }
                            else
                            {
                                pendingAssistant = message;
                                pendingResults = new List<ChatMessage>();
                                pendingCalls = calls;
                                pendingLine = lineNumber;
                            }
                        }
                        else if (message.Role == ChatRole.Tool)
                        {
                            if (pendingAssistant == null)
                            {
                                throw new SessionCorruptException(path, lineNumber, "tool message without an assistant message");
                            }
                            pendingResults!.Add(message);
                            foreach (var result in message.Contents.OfType<FunctionResultContent>())
                            {
                                pendingCalls!.Remove(result.CallId);
                            }
                            if (pendingCalls!.Count == 0)
                            {
                                units.Add(new AssistantExchangeUnit(pendingAssistant, pendingResults));
                                pendingAssistant = null;
                                pendingResults = null;
                                pendingCalls = null;
                                goodEnd = line.End;
                            }
                        }
                        else
                        {
                            throw new SessionCorruptException(path, lineNumber, $"unexpected role '{DisplayText.Safe(message.Role.Value)}'");
                        }
                        break;

                    default:
                        throw new SessionCorruptException(path, lineNumber, $"unknown line type '{DisplayText.Safe(type ?? string.Empty)}'");
                }
            }
        }

        if (header == null)
        {
            throw new SessionCorruptException(path, 1, "missing header");
        }

        // An incomplete trailing unit (or a torn last line) is dropped: truncate to the last complete unit.
        if (goodEnd < bytes.Length)
        {
            stream.SetLength(goodEnd);
            stream.Flush();
        }
        stream.Seek(0, SeekOrigin.End);

        return new LoadedSession(path, header, units, profileName!, prefix!, mode, baselineTree);
    }

    private static SessionHeader ReadHeader(string path, int lineNumber, JsonElement root)
    {
        try
        {
            string schema = root.GetProperty("schema").GetString() ?? string.Empty;
            int version = root.GetProperty("version").GetInt32();
            if (schema != Schema || version != Version)
            {
                throw new SessionCorruptException(path, lineNumber, $"unsupported schema '{DisplayText.Safe(schema)}' version {version}");
            }

            return new SessionHeader(
                SessionId: root.GetProperty("sessionId").GetString() ?? throw new FormatException("sessionId is null"),
                Cwd: root.GetProperty("cwd").GetString() ?? string.Empty,
                Profile: root.GetProperty("profile").GetString() ?? throw new FormatException("profile is null"),
                Prefix: PrefixHashes.FromJson(root.GetProperty("prefix")),
                ParentId: root.TryGetProperty("parentId", out var parent) ? parent.GetString() : null,
                SpawnCallId: root.TryGetProperty("spawnCallId", out var spawn) ? spawn.GetString() : null);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new SessionCorruptException(path, lineNumber, "invalid header: " + ex.Message);
        }
    }

    /// <summary>
    /// Applies one event line: <c>profile</c>, <c>prefix</c> and <c>mode</c> update the latest values, and the first
    /// <c>baseline</c> event whose <c>tree</c> is a tree id sets the baseline. A known kind without its field is corrupt;
    /// other kinds (<c>planAccepted</c>, <c>childSpawned</c>, <c>handoff</c>, kinds of later versions) are ignored.
    /// </summary>
    private static void ReadEvent(string path, int lineNumber, JsonElement root, ref string? profileName, ref PrefixHashes? prefix,
        ref string? mode, ref string? baselineTree)
    {
        try
        {
            string? kind = root.GetProperty("kind").GetString();
            switch (kind)
            {
                case "profile":
                    profileName = root.GetProperty("name").GetString() ?? profileName;
                    break;
                case "prefix":
                    prefix = PrefixHashes.FromJson(root.GetProperty("prefix"));
                    break;
                case "mode":
                    // An unknown mode name keeps the earlier recorded mode.
                    string? recorded = root.GetProperty("mode").GetString();
                    if (AgentModes.TryParse(recorded, out var parsed))
                    {
                        mode = parsed.ToWire();
                    }
                    break;
                case "baseline":
                    // A tree that is not a tree id (any other string, or not a string) is ignored; the first valid one wins.
                    var tree = root.GetProperty("tree");
                    if (baselineTree == null && tree.ValueKind == JsonValueKind.String && IsTreeId(tree.GetString()))
                    {
                        baselineTree = tree.GetString();
                    }
                    break;
                default:
                    // Other kinds (planAccepted, childSpawned, handoff, kinds of later versions) are ignored.
                    break;
            }
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new SessionCorruptException(path, lineNumber, "invalid event: " + ex.Message);
        }
    }

    /// <summary>A SHA-1 or SHA-256 object id: 40 or 64 lowercase hex characters, the only baseline ids written or loaded.</summary>
    internal static bool IsTreeId(string? tree) =>
        tree is { Length: 40 or 64 } && tree.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsBlank(byte[] bytes, int start, int length)
    {
        for (int i = start; i < start + length; i++)
        {
            byte b = bytes[i];
            if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r')
            {
                return false;
            }
        }
        return true;
    }
}
