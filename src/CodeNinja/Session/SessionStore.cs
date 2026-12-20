using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
///     Header line of a session file. <see cref="ClaudeSessionId" /> is set for a child that runs as an interactive
///     <c>claude</c>: the id of its Claude Code session, which a reopened pane resumes.
/// </summary>
public sealed record SessionHeader(
    string SessionId,
    string Cwd,
    string Profile,
    PrefixHashes Prefix,
    string? ParentId = null,
    string? SpawnCallId = null,
    string? ClaudeSessionId = null);

/// <summary>
///     A session file found by <see cref="SessionStore.ListRecent" />: its id (the file name), path and last-write time (UTC).
/// </summary>
public sealed record SessionFileInfo(string SessionId, string FilePath, DateTime LastWriteUtc);

/// <summary>
///     A session file as loaded for resume: its header, its committed units, and the latest profile name and
///     prefix hashes (header values overridden by later <c>profile</c>/<c>prefix</c> events), the latest
///     recorded <c>mode</c> event's mode (null when there is none), the <c>/diff</c> baseline tree id: the first
///     <c>baseline</c> event's <c>tree</c> that is 40 or 64 lowercase hex characters (null when there is none), the
///     active goal: the latest <c>goal</c> event's <c>condition</c> (null when there is none or that event ended the goal),
///     and the latest recorded <c>dirs</c> event's additional directories (null when there is none) along with whether a
///     user message followed it (<see cref="DirsAnnounced" />).
/// </summary>
public sealed record LoadedSession(
    string FilePath,
    SessionHeader Header,
    IReadOnlyList<ExchangeUnit> Units,
    string ProfileName,
    PrefixHashes Prefix,
    string? Mode = null,
    string? BaselineTree = null,
    string? Goal = null,
    IReadOnlyList<string>? AdditionalDirectories = null,
    bool DirsAnnounced = true);

/// <summary>A session file opened by <see cref="SessionStore.Open" />: the store that holds its lock, and what it loaded.</summary>
public sealed record OpenedSession(SessionStore Store, LoadedSession Session);

/// <summary>
///     The session file is locked by another process or store.
/// </summary>
public sealed class SessionInUseException(string path, Exception inner)
    : IOException($"session in use: {path}", inner)
{
    public string FilePath { get; } = path;
}

/// <summary>
///     The JSONL session store: <c>&lt;folder&gt;/&lt;sessionId&gt;.jsonl</c>, one envelope per line
///     <c>{"t":"header"|"msg"|"event","ts":…}</c>. Each exchange unit is one buffered write followed by a flush.
///     The file is created lazily on the first unit or event and stays open with an exclusive lock
///     (<see cref="FileShare.None" />, flock on Unix) until disposed. A new session's <c>/diff</c> baseline is
///     written as a <c>{"t":"event","kind":"baseline","tree":"&lt;id&gt;"}</c> line right after the header, in the same
///     buffered write that creates the file, and never later.
/// </summary>
public sealed class SessionStore : IDisposable
{
    public const string Schema = "codeninja.session";
    public const int Version = 1;

    // MEAI's own source-generated metadata for ChatMessage and its contents.
    private static readonly JsonTypeInfo<ChatMessage> _messageType = AIJsonUtilities.DefaultOptions.GetTypeInfo<ChatMessage>();

    // What File.GetLastWriteTimeUtc reports for a file that does not exist.
    private static readonly DateTime _missingFileTime = DateTime.FromFileTimeUtc(0);

    private readonly Func<SessionHeader>? _headerFactory;
    private readonly Lock _lock = new();
    private bool _disposed;
    private FileStream? _stream;

    private SessionStore(
        string filePath,
        string sessionId,
        Func<SessionHeader>? headerFactory,
        FileStream? stream,
        string? baselineTree)
    {
        FilePath = filePath;
        SessionId = sessionId;
        _headerFactory = headerFactory;
        _stream = stream;
        BaselineTree = baselineTree;
    }

    public string FilePath { get; }
    public string SessionId { get; }

    /// <summary>
    ///     The session's <c>/diff</c> baseline tree id: the one given to <see cref="Create" /> or <see cref="SetBaselineTree" />,
    ///     or the one <see cref="Open" /> loaded from the file; null when the session has none.
    /// </summary>
    public string? BaselineTree { get; private set; }

    /// <summary>
    ///     Whether the file exists and is held by this store.
    /// </summary>
    public bool IsCreated
    {
        get
        {
            lock (_lock)
            {
                return _stream != null;
            }
        }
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

    public static string PathFor(string folder, string sessionId)
    {
        return Path.Combine(folder, sessionId + ".jsonl");
    }

    /// <summary>
    ///     A store for a new session. Nothing touches the disk until the first unit or event; the header is built
    ///     by <paramref name="headerFactory" /> at that moment.
    /// </summary>
    /// <param name="baselineTree">
    ///     The session's <c>/diff</c> baseline tree id (40 or 64 lowercase hex characters), written
    ///     as a <c>baseline</c> event right after the header when the file is created; null for none.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="baselineTree" /> is not a tree id.</exception>
    public static SessionStore Create(string folder, string sessionId, Func<SessionHeader> headerFactory, string? baselineTree = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(headerFactory);

        if (baselineTree != null && !IsTreeId(baselineTree))
        {
            throw new ArgumentException("The baseline tree id must be 40 or 64 lowercase hex characters.", nameof(baselineTree));
        }

        return new SessionStore(PathFor(folder, sessionId), sessionId, headerFactory, null, baselineTree);
    }

    /// <summary>
    ///     Supplies a new session's <c>/diff</c> baseline after <see cref="Create" />, for a start that captures it later; it
    ///     is written like one given to <see cref="Create" />, so it must arrive before the file exists.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="baselineTree" /> is not a tree id.</exception>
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
    ///     Locks and loads an existing session file. A torn tail (partial last line, or a trailing assistant message
    ///     without all its results) is dropped and the file truncated to the end of the last complete unit.
    /// </summary>
    /// <exception cref="SessionInUseException">The file is locked elsewhere.</exception>
    /// <exception cref="SessionCorruptException">A line before the tail cannot be loaded.</exception>
    public static OpenedSession Open(string path)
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
            var store = new SessionStore(path, loaded.Header.SessionId, null, stream, loaded.BaselineTree);

            return new OpenedSession(store, loaded);
        }
        catch
        {
            stream.Dispose();

            throw;
        }
    }

    /// <summary>
    ///     The most recently written <c>&lt;uuid&gt;.jsonl</c> in <paramref name="folder" /> (ties broken by the higher id),
    ///     excluding diagnostics logs, dotted child files and <paramref name="excludeId" />; null when there is none.
    /// </summary>
    public static string? FindLatest(string folder, string? excludeId)
    {
        return ListRecent(folder, excludeId, 1).FirstOrDefault()?.FilePath;
    }

    /// <summary>
    ///     Up to <paramref name="max" /> session files of <paramref name="folder" />, newest first, by <see cref="FindLatest" />'s
    ///     rules; empty when the folder does not exist. No file is opened or locked, and a file deleted while listing is left out.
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
            .Where(f => f.LastWriteUtc != _missingFileTime)
            .OrderByDescending(f => f.LastWriteUtc)
            .ThenByDescending(f => f.SessionId, StringComparer.Ordinal)
            .Take(max)
            .ToList();
    }

    /// <summary>
    ///     Writes every message of <paramref name="unit" /> as one buffered write, then flushes. Accepted JSON-shaped CLR
    ///     values in MEAI <see cref="object" /> slots (call arguments, tool results and additional properties) are
    ///     normalized to <see cref="JsonElement" /> before serialization so reflection-free metadata handles them;
    ///     unnormalized non-JSON CLR objects still throw <see cref="NotSupportedException" /> without touching the file.
    /// </summary>
    public void AppendUnit(ExchangeUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        EnsureCreated();
        var buffer = new MemoryStream();
        foreach (var message in unit.Messages)
        {
            WriteMessageLine(buffer, NormalizeForPersistence(message), _messageType);
        }

        Append(buffer);
    }

    private static ChatMessage NormalizeForPersistence(ChatMessage message)
    {
        var propertiesNeedNormalization = NeedsNormalization(message.AdditionalProperties);
        var contentsNeedNormalization = false;
        foreach (var content in message.Contents)
        {
            if (ContentNeedsNormalization(content))
            {
                contentsNeedNormalization = true;
                break;
            }
        }

        if (!propertiesNeedNormalization && !contentsNeedNormalization)
        {
            return message;
        }

        var normalizedContents = new List<AIContent>(message.Contents.Count);
        foreach (var content in message.Contents)
        {
            normalizedContents.Add(NormalizeContent(content));
        }

        return new ChatMessage(message.Role, normalizedContents)
        {
            MessageId = message.MessageId,
            AuthorName = message.AuthorName,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = NormalizeProperties(message.AdditionalProperties)
        };
    }

    private static bool ContentNeedsNormalization(AIContent content)
    {
        if (NeedsNormalization(content.AdditionalProperties))
        {
            return true;
        }

        return content switch
        {
            FunctionCallContent { Arguments: { } arguments } => arguments.Values.Any(v => !MeaiJson.IsNormalizedValue(v)),
            FunctionResultContent result => !MeaiJson.IsNormalizedValue(result.Result),
            _ => false
        };
    }

    private static AIContent NormalizeContent(AIContent content)
    {
        if (!ContentNeedsNormalization(content))
        {
            return content;
        }

        return content switch
        {
            FunctionCallContent call => new FunctionCallContent(
                call.CallId,
                call.Name,
                MeaiJson.NormalizeArguments(call.Arguments, allowUnsupportedPlaceholder: false))
            {
                InformationalOnly = call.InformationalOnly,
                RawRepresentation = call.RawRepresentation,
                AdditionalProperties = NormalizeProperties(call.AdditionalProperties)
            },
            FunctionResultContent result => new FunctionResultContent(
                result.CallId,
                MeaiJson.NormalizeValue(result.Result, allowUnsupportedPlaceholder: false))
            {
                AdditionalProperties = NormalizeProperties(result.AdditionalProperties)
            },
            TextContent text => new TextContent(text.Text)
            {
                AdditionalProperties = NormalizeProperties(text.AdditionalProperties)
            },
            TextReasoningContent reasoning => new TextReasoningContent(reasoning.Text)
            {
                ProtectedData = reasoning.ProtectedData,
                AdditionalProperties = NormalizeProperties(reasoning.AdditionalProperties)
            },
            _ => content
        };
    }

    private static bool NeedsNormalization(AdditionalPropertiesDictionary? properties)
    {
        if (properties is null)
        {
            return false;
        }

        foreach (var (_, value) in properties)
        {
            if (!MeaiJson.IsNormalizedValue(value))
            {
                return true;
            }
        }

        return false;
    }

    private static AdditionalPropertiesDictionary? NormalizeProperties(AdditionalPropertiesDictionary? properties)
    {
        if (properties is null)
        {
            return null;
        }

        var normalized = new AdditionalPropertiesDictionary();
        foreach (var (key, value) in properties)
        {
            normalized[key] = MeaiJson.NormalizeValue(value, allowUnsupportedPlaceholder: false);
        }

        return normalized;
    }

    private static void WriteMessageLine(MemoryStream buffer, ChatMessage message, JsonTypeInfo<ChatMessage> typeInfo)
    {
        WriteLine(buffer, "msg", w =>
        {
            w.WritePropertyName("msg");
            JsonSerializer.Serialize(w, message, typeInfo);
        });
    }

    /// <summary>Reserve a new child file immediately, refusing to overwrite existing transcripts.</summary>
    public void Initialize()
    {
        EnsureCreated();
    }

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

    /// <summary>
    ///     Records the mode announced to the model: <c>{"t":"event","kind":"mode","mode":"&lt;m&gt;"}</c>.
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
    ///     Records the session's active additional directories: <c>{"t":"event","kind":"dirs","dirs":["…"]}</c>.
    /// </summary>
    public void AppendDirsEvent(IReadOnlyList<string> dirs)
    {
        ArgumentNullException.ThrowIfNull(dirs);
        foreach (var dir in dirs)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(dir);
        }

        EnsureCreated();
        var buffer = new MemoryStream();
        WriteLine(buffer, "event", w =>
        {
            w.WriteString("kind", "dirs");
            w.WriteStartArray("dirs");
            foreach (var dir in dirs)
            {
                w.WriteStringValue(dir);
            }

            w.WriteEndArray();
        });

        Append(buffer);
    }

    /// <summary>
    ///     Records the session's goal (<c>/goal</c>): a set goal as <c>{"t":"event","kind":"goal","condition":"&lt;text&gt;"}</c>,
    ///     or, with a null <paramref name="condition" />, its end as
    ///     <c>{"t":"event","kind":"goal","condition":null,"outcome":"&lt;outcome&gt;"}</c> (<c>cleared</c>, <c>achieved</c> or
    ///     <c>impossible</c>).
    /// </summary>
    public void AppendGoalEvent(string? condition, string? outcome)
    {
        if (condition != null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(condition);
        }
        else
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(outcome);
        }

        EnsureCreated();
        var buffer = new MemoryStream();
        WriteLine(buffer, "event", w =>
        {
            w.WriteString("kind", "goal");
            if (condition != null)
            {
                w.WriteString("condition", condition);
            }
            else
            {
                w.WriteNull("condition");
                w.WriteString("outcome", outcome);
            }
        });

        Append(buffer);
    }

    /// <summary>
    ///     Records an accepted plan handoff: <c>{"t":"event","kind":"planAccepted","path":"&lt;project-relative path&gt;"}</c>.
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
    ///     Records a handoff: <c>{"t":"event","kind":"handoff","from":"&lt;old id&gt;","to":"&lt;new id&gt;","file":"&lt;project-relative path&gt;"}</c>.
    ///     The same line goes into both sessions' files, so the link can be followed from either side.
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

    /// <summary>
    ///     Records a profile/prefix transition as one buffered write: the <c>profile</c> event line (when
    ///     <paramref name="profileName" /> is non-null), then the <c>prefix</c> event line (when <paramref name="prefix" />
    ///     is non-null). Either both lines reach the file or neither does. A no-op when both are null.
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

    /// <summary>
    ///     Creates the file (header first, then the baseline event when there is one) before a unit's lines are stamped, so
    ///     timestamps stay in file order.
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
                if (header.ParentId is not null)
                {
                    w.WriteString("parentId", header.ParentId);
                }

                if (header.SpawnCallId is not null)
                {
                    w.WriteString("spawnCallId", header.SpawnCallId);
                }

                if (header.ClaudeSessionId is not null)
                {
                    w.WriteString("claudeSessionId", header.ClaudeSessionId);
                }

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
    ///     One buffered write, then a flush. On failure the file is cut back (best effort) to where the write began,
    ///     so a partial write never leaves a broken line in the middle of the file.
    /// </summary>
    private static void WriteAll(FileStream stream, MemoryStream lines)
    {
        var start = stream.Position;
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
        // One read into one buffer; the file is locked, so its length holds.
        var bytes = new byte[stream.Length];
        stream.Position = 0;
        stream.ReadExactly(bytes);

        var reader = new SessionFileReader(path, bytes);
        reader.ReadLines();
        var loaded = reader.ToLoadedSession();

        // An incomplete trailing unit (or a torn last line) is dropped: truncate to the last complete unit.
        if (reader.GoodEnd < bytes.Length)
        {
            stream.SetLength(reader.GoodEnd);
            stream.Flush();
        }

        stream.Seek(0, SeekOrigin.End);

        return loaded;
    }

    private static SessionHeader ReadHeader(string path, int lineNumber, JsonElement root)
    {
        try
        {
            var schema = root.GetProperty("schema").GetString() ?? string.Empty;
            var version = root.GetProperty("version").GetInt32();

            if (schema != Schema || version != Version)
            {
                throw new SessionCorruptException(path, lineNumber, $"unsupported schema '{DisplayText.Safe(schema)}' version {version}");
            }

            return new SessionHeader(
                root.GetProperty("sessionId").GetString() ?? throw new FormatException("sessionId is null"),
                root.GetProperty("cwd").GetString() ?? string.Empty,
                root.GetProperty("profile").GetString() ?? throw new FormatException("profile is null"),
                PrefixHashes.FromJson(root.GetProperty("prefix")),
                root.TryGetProperty("parentId", out var parent) ? parent.GetString() : null,
                root.TryGetProperty("spawnCallId", out var spawn) ? spawn.GetString() : null,
                root.TryGetProperty("claudeSessionId", out var claude) ? claude.GetString() : null);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new SessionCorruptException(path, lineNumber, "invalid header: " + ex.Message);
        }
    }

    /// <summary>A SHA-1 or SHA-256 object id: 40 or 64 lowercase hex characters, the only baseline ids written or loaded.</summary>
    internal static bool IsTreeId(string? tree)
    {
        return tree is { Length: 40 or 64 } && !tree.AsSpan().ContainsAnyExcept(_lowerHex);
    }

    private static readonly SearchValues<char> _lowerHex = SearchValues.Create("0123456789abcdef");

    /// <summary>
    ///     Reads one line's shape without building a document: the string value of its last top-level <c>t</c> (null when
    ///     that is missing or not a string, or the line is no object) and where its last top-level <c>msg</c> value lies
    ///     (length -1 when there is none). It validates the whole line as one JSON value, as a document parse would.
    /// </summary>
    /// <exception cref="JsonException">The line is not one valid JSON value.</exception>
    private static LineShape Scan(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line);

        if (!reader.Read())
        {
            throw new JsonException("empty line");
        }

        var shape = new LineShape(null, 0, -1);
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            shape = ScanObject(ref reader);
        }
        else
        {
            reader.Skip();
        }

        // Only whitespace may follow the value; the reader throws on anything else.
        if (reader.Read())
        {
            throw new JsonException("more than one JSON value");
        }

        return shape;
    }

    /// <summary>Reads an object's members, from just after its start to its end, keeping the last <c>t</c> and <c>msg</c>.</summary>
    private static LineShape ScanObject(ref Utf8JsonReader reader)
    {
        string? type = null;
        int messageStart = 0, messageLength = -1;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isType = reader.ValueTextEquals("t"u8);
            var isMessage = !isType && reader.ValueTextEquals("msg"u8);
            reader.Read();
            if (isType)
            {
                type = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                reader.Skip();
            }
            else if (isMessage)
            {
                messageStart = (int)reader.TokenStartIndex;
                reader.Skip();
                messageLength = (int)reader.BytesConsumed - messageStart;
            }
            else
            {
                reader.Skip();
            }
        }

        return new LineShape(type, messageStart, messageLength);
    }

    private readonly record struct LineShape(string? Type, int MessageStart, int MessageLength);

    private static bool IsBlank(byte[] bytes, int start, int length)
    {
        for (var i = start; i < start + length; i++)
        {
            var b = bytes[i];

            if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Reads a session file's lines in order and keeps what they leave: the header, the latest profile name, prefix
    ///     hashes, mode and goal, the baseline tree, the committed units, and <see cref="GoodEnd" />, where the last complete
    ///     unit (or line outside a unit) ends. An assistant message with calls stays pending until tool messages answer
    ///     every call.
    /// </summary>
    private sealed class SessionFileReader(string path, byte[] bytes)
    {
        private readonly List<ExchangeUnit> _units = new();
        private List<string>? _additionalDirectories;
        private string? _baselineTree;
        private bool _dirsAnnounced = true;
        private string? _goal;
        private SessionHeader? _header;
        private string? _mode;
        private ChatMessage? _pendingAssistant;
        private HashSet<string>? _pendingCalls;
        private List<ChatMessage>? _pendingResults;
        private PrefixHashes? _prefix;
        private string? _profileName;

        /// <summary>The end of the last complete unit or line outside a unit; the file is cut back to it.</summary>
        public long GoodEnd { get; private set; }

        public void ReadLines()
        {
            var lines = SplitLines(bytes);
            var lastContent = lines.FindLastIndex(l => !IsBlank(bytes, l.Start, l.Length));
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (IsBlank(bytes, line.Start, line.Length))
                {
                    if (_pendingAssistant == null)
                    {
                        GoodEnd = line.End;
                    }

                    continue;
                }

                if (!ReadLine(line, i + 1, isTail: i == lastContent))
                {
                    break;
                }
            }
        }

        /// <exception cref="SessionCorruptException">The file has no header.</exception>
        public LoadedSession ToLoadedSession()
        {
            if (_header == null)
            {
                throw new SessionCorruptException(path, 1, "missing header");
            }

            return new LoadedSession(path, _header, _units, _profileName!, _prefix!, _mode, _baselineTree, _goal, _additionalDirectories, _dirsAnnounced);
        }

        /// <summary>The lines of <paramref name="file" />, each with where it ends (after its '\n').</summary>
        private static List<LineBounds> SplitLines(byte[] file)
        {
            var lines = new List<LineBounds>();
            var start = 0;
            while (start < file.Length)
            {
                var newline = Array.IndexOf(file, (byte)'\n', start);
                if (newline < 0)
                {
                    lines.Add(new LineBounds(start, file.Length - start, file.Length, Terminated: false));

                    break;
                }

                lines.Add(new LineBounds(start, newline - start, newline + 1, Terminated: true));
                start = newline + 1;
            }

            return lines;
        }

        /// <summary>Reads one non-blank line.</summary>
        /// <returns>False for a torn tail, which ends the read.</returns>
        private bool ReadLine(LineBounds line, int lineNumber, bool isTail)
        {
            LineShape shape;
            try
            {
                // A line without its '\n' was never completely written.
                if (!line.Terminated && isTail)
                {
                    return false;
                }

                shape = Scan(bytes.AsSpan(line.Start, line.Length));
            }
            catch (JsonException)
            {
                if (isTail)
                {
                    return false; // torn tail
                }

                throw new SessionCorruptException(path, lineNumber, "unparseable JSON");
            }

            if (_header == null)
            {
                ReadHeaderLine(line, lineNumber, shape.Type);

                return true;
            }

            switch (shape.Type)
            {
                case "event":
                    ReadEventLine(line, lineNumber);

                    break;

                case "msg":
                    ReadMessageLine(line, lineNumber, shape);

                    break;

                default:
                    throw new SessionCorruptException(path, lineNumber, $"unknown line type '{DisplayText.Safe(shape.Type ?? string.Empty)}'");
            }

            return true;
        }

        private void ReadHeaderLine(LineBounds line, int lineNumber, string? type)
        {
            if (type != "header")
            {
                throw new SessionCorruptException(path, lineNumber, "missing header");
            }

            using var doc = JsonDocument.Parse(bytes.AsMemory(line.Start, line.Length));
            _header = ReadHeader(path, lineNumber, doc.RootElement);
            _profileName = _header.Profile;
            _prefix = _header.Prefix;
            GoodEnd = line.End;
        }

        private void ReadEventLine(LineBounds line, int lineNumber)
        {
            if (_pendingAssistant != null)
            {
                throw new SessionCorruptException(path, lineNumber, "event inside an incomplete unit");
            }

            using (var doc = JsonDocument.Parse(bytes.AsMemory(line.Start, line.Length)))
            {
                ReadEvent(lineNumber, doc.RootElement);
            }

            GoodEnd = line.End;
        }

        /// <summary>
        ///     Applies one event line: <c>profile</c>, <c>prefix</c>, <c>mode</c> and <c>goal</c> update the latest values, and
        ///     the first <c>baseline</c> event whose <c>tree</c> is a tree id sets the baseline. A known kind without its field
        ///     is corrupt, and so is a <c>goal</c> whose <c>condition</c> is neither a string nor null; other kinds
        ///     (<c>planAccepted</c>, <c>childSpawned</c>, <c>handoff</c>, kinds of later versions) are ignored.
        /// </summary>
        private void ReadEvent(int lineNumber, JsonElement root)
        {
            try
            {
                var kind = root.GetProperty("kind").GetString();
                switch (kind)
                {
                    case "profile":
                        _profileName = root.GetProperty("name").GetString() ?? _profileName;

                        break;
                    case "prefix":
                        _prefix = PrefixHashes.FromJson(root.GetProperty("prefix"));

                        break;
                    case "mode":
                        // An unknown mode name keeps the earlier recorded mode.
                        var recorded = root.GetProperty("mode").GetString();
                        if (AgentModes.TryParse(recorded, out var parsed))
                        {
                            _mode = parsed.ToWire();
                        }

                        break;
                    case "baseline":
                        // A tree that is not a tree id (any other string, or not a string) is ignored; the first valid one wins.
                        var tree = root.GetProperty("tree");
                        if (_baselineTree == null && tree.ValueKind == JsonValueKind.String && IsTreeId(tree.GetString()))
                        {
                            _baselineTree = tree.GetString();
                        }

                        break;
                    case "goal":
                        // A set goal names its condition; an ended one has a null condition.
                        var condition = root.GetProperty("condition");
                        _goal = condition.ValueKind switch
                        {
                            JsonValueKind.String => condition.GetString(),
                            JsonValueKind.Null => null,
                            _ => throw new FormatException("goal condition is neither a string nor null")
                        };

                        break;
                    case "dirs":
                        _additionalDirectories = ReadDirs(root.GetProperty("dirs"));
                        _dirsAnnounced = false;

                        break;
                }
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw new SessionCorruptException(path, lineNumber, "invalid event: " + ex.Message);
            }
        }

        private static List<string> ReadDirs(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("dirs is not an array");
            }

            var dirs = new List<string>();
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    throw new FormatException("dirs entry is not a nonempty string");
                }

                dirs.Add(item.GetString()!);
            }

            return dirs;
        }

        private void ReadMessageLine(LineBounds line, int lineNumber, LineShape shape)
        {
            var message = ReadMessage(line, lineNumber, shape);
            if (message.Role == ChatRole.User)
            {
                AddUserMessage(message, line, lineNumber);
            }
            else if (message.Role == ChatRole.Assistant)
            {
                AddAssistantMessage(message, line, lineNumber);
            }
            else if (message.Role == ChatRole.Tool)
            {
                AddToolMessage(message, line, lineNumber);
            }
            else
            {
                throw new SessionCorruptException(path, lineNumber, $"unexpected role '{DisplayText.Safe(message.Role.Value)}'");
            }
        }

        private ChatMessage ReadMessage(LineBounds line, int lineNumber, LineShape shape)
        {
            try
            {
                // Deserialized straight from the line's bytes: the value's own span, as JsonElement.Deserialize reads it.
                if (shape.MessageLength < 0)
                {
                    throw new KeyNotFoundException();
                }

                var json = bytes.AsSpan(line.Start, line.Length).Slice(shape.MessageStart, shape.MessageLength);

                return JsonSerializer.Deserialize(json, _messageType) ?? throw new JsonException("null message");
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or NotSupportedException or InvalidOperationException or ArgumentException or FormatException)
            {
                throw new SessionCorruptException(path, lineNumber, "unreadable message: " + DisplayText.Safe(ex.Message));
            }
        }

        private void AddUserMessage(ChatMessage message, LineBounds line, int lineNumber)
        {
            if (_pendingAssistant != null)
            {
                throw new SessionCorruptException(path, lineNumber, "user message inside an incomplete unit");
            }

            _units.Add(new UserExchangeUnit(message));
            _dirsAnnounced = true;
            GoodEnd = line.End;
        }

        /// <summary>An assistant message without calls is a unit; one with calls waits for their results.</summary>
        private void AddAssistantMessage(ChatMessage message, LineBounds line, int lineNumber)
        {
            if (_pendingAssistant != null)
            {
                throw new SessionCorruptException(path, lineNumber, "assistant message inside an incomplete unit");
            }

            var calls = message.Contents.OfType<FunctionCallContent>().Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);
            if (calls.Count == 0)
            {
                _units.Add(new AssistantExchangeUnit(message));
                GoodEnd = line.End;
            }
            else
            {
                _pendingAssistant = message;
                _pendingResults = new List<ChatMessage>();
                _pendingCalls = calls;
            }
        }

        /// <summary>A tool message answers pending calls; the one that answers the last call completes the unit.</summary>
        private void AddToolMessage(ChatMessage message, LineBounds line, int lineNumber)
        {
            if (_pendingAssistant == null)
            {
                throw new SessionCorruptException(path, lineNumber, "tool message without an assistant message");
            }

            _pendingResults!.Add(message);
            foreach (var result in message.Contents.OfType<FunctionResultContent>())
            {
                _pendingCalls!.Remove(result.CallId);
            }

            if (_pendingCalls!.Count == 0)
            {
                _units.Add(new AssistantExchangeUnit(_pendingAssistant, _pendingResults));
                _pendingAssistant = null;
                _pendingResults = null;
                _pendingCalls = null;
                GoodEnd = line.End;
            }
        }
    }

    /// <summary>One line of a session file: its start and length (without the '\n'), where it ends, and whether it has its '\n'.</summary>
    private readonly record struct LineBounds(int Start, int Length, long End, bool Terminated);
}
