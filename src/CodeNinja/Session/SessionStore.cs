using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>Reopened panes need <see cref="ClaudeSessionId" /> to resume the child's interactive Claude Code session.</summary>
public sealed record SessionHeader(
    string SessionId,
    string Cwd,
    string Profile,
    PrefixHashes Prefix,
    string? ParentId = null,
    string? SpawnCallId = null,
    string? ClaudeSessionId = null)
{
    internal bool IsRoot => ParentId == null && SpawnCallId == null && ClaudeSessionId == null &&
                            Guid.TryParse(SessionId, out var id) && SessionId == id.ToString();
}

public sealed record SessionFileInfo(string SessionId, string FilePath, DateTime LastWriteUtc);

/// <summary>On resume, use the loaded profile and prefix. Later events can supersede the header.</summary>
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
    bool DirsAnnounced = true)
{
    // A later removal changes write scope but cannot remove earlier instructions from the transcript.
    internal IReadOnlySet<string>? DirectoryHistory { get; init; }
    internal bool PendingCopy { get; init; }
}

/// <summary>Dispose the store to release the exclusive session file lock.</summary>
public sealed record OpenedSession(SessionStore Store, LoadedSession Session);

public sealed class SessionInUseException(string path, Exception inner)
    : IOException($"session in use: {path}", inner)
{
    public string FilePath { get; } = path;
}

public sealed partial class SessionStore : IDisposable
{
    public const string Schema = "codeninja.session";
    public const int Version = 1;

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

    public string? BaselineTree { get; private set; }
    // A validated copy also owns a prewritten header, but has no prior usage or archive state.
    internal bool IsResumed { get; private init; }
    internal bool HasLocalHistory { get; private init; }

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

    /// <summary>The baseline must arrive before the first write because it is saved with the header.</summary>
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
    ///     Opening can truncate an interrupted write at the tail, including an assistant message missing tool results.
    ///     Corruption before the tail is fatal.
    /// </summary>
    public static OpenedSession Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var stream = OpenExclusive(path, FileAccess.ReadWrite);
        try
        {
            return BindLoaded(stream, Load(path, stream), resumed: true);
        }
        catch
        {
            stream.Dispose();

            throw;
        }
    }

    // Opening from an editor is not consent to repair. Verify identity and every tool pair
    // before replay, and keep the same exclusive handle through adoption and later appends.
    internal static OpenedSession OpenIntactRoot(string folder, string id, string project, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(id, out var guid) || guid.ToString() != id) throw new ArgumentException("Expected a root session ID.", nameof(id));
        var path = PathFor(folder, id);
        if (new FileInfo(path).LinkTarget != null) throw new InvalidDataException("Linked session file.");
        var stream = OpenExclusive(path, FileAccess.ReadWrite);
        try
        {
            var loaded = ReadIntactRoot(stream, id, null, cancellationToken);
            if (ProjectTrust.Canonical(loaded.Header.Cwd) != project)
            {
                throw new InvalidDataException("Incomplete session or workspace mismatch.");
            }

            return BindLoaded(stream, loaded, resumed: true);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // The caller verifies the root against the current or historical workspace before replay.
    internal static LoadedSession ReadIntactRoot(FileStream stream, string id, ConversationEvents? events, CancellationToken cancellationToken)
    {
        var bytes = ReadSnapshot(stream);
        var reader = new SessionFileReader(stream.Name, bytes, validateCopy: true) { Events = events };
        reader.ReadLines(cancellationToken);
        var loaded = reader.ToLoadedSession();
        if (reader.GoodEnd != bytes.Length || !loaded.Header.IsRoot || loaded.Header.SessionId != id ||
            !Path.IsPathFullyQualified(loaded.Header.Cwd) || string.IsNullOrWhiteSpace(loaded.Header.Profile))
        {
            throw new InvalidDataException("Incomplete session or workspace mismatch.");
        }

        return loaded;
    }

    internal static FileStream OpenExclusive(string path, FileAccess access)
    {
        try
        {
            return new FileStream(path, FileMode.Open, access, FileShare.None);
        }
        catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException)
        {
            throw new SessionInUseException(path, ex);
        }
    }

    private static OpenedSession BindLoaded(FileStream stream, LoadedSession loaded, bool resumed)
    {
        // The file exists, so this store never writes a header or a baseline line.
        var store = new SessionStore(loaded.FilePath, loaded.Header.SessionId, null, stream, loaded.BaselineTree)
        {
            IsResumed = resumed,
            // Copied exchanges belong to the source until the first local prompt clears the copy marker.
            HasLocalHistory = loaded.Units.Count != 0 && !loaded.PendingCopy
        };
        return new OpenedSession(store, loaded);
    }

    public static string? FindLatest(string folder, string? excludeId)
    {
        return ListRecent(folder, excludeId, 1).FirstOrDefault()?.FilePath;
    }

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
    ///     MEAI's object slots can contain CLR types unknown to the reflection-free serializer. Normalize them to
    ///     <see cref="JsonElement" /> and reject unsupported values before touching the file.
    /// </summary>
    public void AppendUnit(ExchangeUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        var messages = unit.Messages.Select(NormalizeForPersistence).ToArray();
        EnsureCreated();
        var buffer = new MemoryStream();
        foreach (var message in messages)
        {
            WriteMessageLine(buffer, message, _messageType);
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

    /// <summary>Write the handoff to both sessions so the link can be followed from either side.</summary>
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

    /// <summary>Write both events together so a failed transition does not leave a new profile with the old prefix.</summary>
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

    /// <summary>Create the file before stamping the first unit so timestamps stay in file order.</summary>
    internal void EnsureCreated()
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

    private FileStream CreateFile(bool forPublication = false)
    {
        var header = _headerFactory!();
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            // Allow Windows to rename the locked staging file, not to open it for reading or writing.
            Share = forPublication && OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None
        };
        if (forPublication && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        FileStream stream;
        try
        {
            stream = new FileStream(FilePath, options);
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
            // CreateNew succeeded. Don't leave a broken header as the latest session or block a retry.
            try
            {
                stream.Dispose();
            }
            finally
            {
                AtomicFile.TryDelete(FilePath);
            }

            throw;
        }
    }

    /// <summary>Roll back partial writes so later appends don't turn a recoverable tail into mid-file corruption.</summary>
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

    // A turn may still be in progress. Read the persisted bytes through the owner's exclusive
    // handle, without creating an unused file, validating a partial turn or moving the append point.
    internal byte[] ReadOwnedSnapshot()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var stream = _stream ?? throw new InvalidOperationException("The session file has not been created.");
            var position = stream.Position;
            try
            {
                return ReadSnapshot(stream);
            }
            finally
            {
                stream.Position = position;
            }
        }
    }

    private static byte[] ReadSnapshot(FileStream stream)
    {
        // The exclusive lock keeps the length stable during the read.
        if (stream.Length > Array.MaxLength)
        {
            throw new IOException("Session is too large to load.");
        }

        var bytes = new byte[stream.Length];
        stream.Position = 0;
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static LoadedSession Load(string path, FileStream stream)
    {
        var bytes = ReadSnapshot(stream);
        var reader = new SessionFileReader(path, bytes);
        reader.ReadLines();
        var loaded = reader.ToLoadedSession();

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

    /// <summary>Git repositories can use either SHA-1 or SHA-256 object IDs.</summary>
    internal static bool IsTreeId(string? tree)
    {
        return tree is { Length: 40 or 64 } && !tree.AsSpan().ContainsAnyExcept(_lowerHex);
    }

    private static readonly SearchValues<char> _lowerHex = SearchValues.Create("0123456789abcdef");

    /// <summary>Match a document parse without allocating a document: validate the whole line and use the last duplicate key.</summary>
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

    private sealed class SessionFileReader(string path, byte[] bytes, bool validateCopy = false)
    {
        // Fork snapshots need event positions, unlike resume which only needs the final state.
        internal ConversationEvents? Events { get; init; }

        private readonly HashSet<string> _seenCallIds = new(StringComparer.Ordinal);
        private readonly List<ExchangeUnit> _units = new();
        // Every pinned spelling must pass trust checks, even on a case-sensitive Windows directory.
        private readonly HashSet<string> _directoryHistory = new(StringComparer.Ordinal);
        private List<string>? _additionalDirectories;
        private string? _baselineTree;
        private bool _dirsAnnounced = true;
        private string? _goal;
        private SessionHeader? _header;
        private string? _mode;
        private bool _pendingCopy;
        private ChatMessage? _pendingAssistant;
        private HashSet<string>? _pendingCalls;
        private List<ChatMessage>? _pendingResults;
        private PrefixHashes? _prefix;
        private string? _profileName;

        /// <summary>Recovery truncates here, so don't advance past an assistant message until every call has a result.</summary>
        public long GoodEnd { get; private set; }

        public void ReadLines(CancellationToken cancellationToken = default)
        {
            // Tail recovery needs the last nonblank byte, not an array of every line boundary.
            var lastContent = bytes.AsSpan().LastIndexOfAnyExcept(" \t\r\n"u8);
            var lineNumber = 0;
            for (var start = 0; start < bytes.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lineNumber++;
                var newline = Array.IndexOf(bytes, (byte)'\n', start);
                var line = newline < 0
                    ? new LineBounds(start, bytes.Length - start, bytes.Length, Terminated: false)
                    : new LineBounds(start, newline - start, newline + 1, Terminated: true);
                start = line.End;
                if (IsBlank(bytes, line.Start, line.Length))
                {
                    if (_pendingAssistant == null)
                    {
                        GoodEnd = line.End;
                    }

                    continue;
                }

                if (!ReadLine(line, lineNumber, isTail: line.End > lastContent))
                {
                    break;
                }
            }
        }

        public LoadedSession ToLoadedSession()
        {
            if (_header == null)
            {
                throw new SessionCorruptException(path, 1, "missing header");
            }

            return new LoadedSession(path, _header, _units, _profileName!, _prefix!, _mode, _baselineTree, _goal, _additionalDirectories, _dirsAnnounced)
            {
                PendingCopy = _pendingCopy,
                DirectoryHistory = _directoryHistory.Count == 0 ? null : _directoryHistory
            };
        }

        private bool ReadLine(LineBounds line, int lineNumber, bool isTail)
        {
            // A line without its '\n' was never completely written.
            if (!line.Terminated) return false;

            var json = bytes.AsMemory(line.Start, line.Length);
            JsonDocument? document = null;
            LineShape shape;
            try
            {
                if (validateCopy)
                {
                    // Reject duplicate keys at any depth. Reuse this parse instead of scanning the line again.
                    document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
                    var root = document.RootElement;
                    var type = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("t"u8, out var t) && t.ValueKind == JsonValueKind.String
                        ? t.GetString() : null;
                    shape = new LineShape(type, 0, -1);
                }
                else
                {
                    // Ordinary resume avoids a document allocation for message lines.
                    shape = Scan(json.Span);
                    if (shape.Type is "header" or "event") document = JsonDocument.Parse(json);
                }
            }
            catch (Exception ex) when (ex is JsonException || validateCopy && ex is InvalidOperationException)
            {
                document?.Dispose();
                if (isTail) return false;
                throw new SessionCorruptException(path, lineNumber, "unparseable JSON");
            }

            using (document)
            {
                ApplyLine(line, lineNumber, shape, document?.RootElement ?? default);
            }
            return true;
        }

        private void ApplyLine(LineBounds line, int lineNumber, LineShape shape, JsonElement root)
        {
            if (_header == null)
            {
                if (shape.Type != "header") throw new SessionCorruptException(path, lineNumber, "missing header");
                _header = ReadHeader(path, lineNumber, root);
                _profileName = _header.Profile;
                _prefix = _header.Prefix;
                GoodEnd = line.End;
                return;
            }

            switch (shape.Type)
            {
                case "event":
                    if (_pendingAssistant != null) throw new SessionCorruptException(path, lineNumber, "event inside an incomplete unit");
                    ReadEvent(lineNumber, root);
                    GoodEnd = line.End;
                    break;
                case "msg":
                    ReadMessageLine(line, lineNumber, ReadMessage(line, lineNumber, shape, root));
                    break;
                default:
                    throw new SessionCorruptException(path, lineNumber, $"unknown line type '{DisplayText.Safe(shape.Type ?? string.Empty)}'");
            }
        }

        /// <summary>Ignore unknown event kinds so sessions written by later versions can still resume.</summary>
        private void ReadEvent(int lineNumber, JsonElement root)
        {
            try
            {
                var kind = root.GetProperty("kind").GetString();
                if (validateCopy && string.IsNullOrWhiteSpace(kind))
                {
                    throw new FormatException("missing event kind");
                }

                switch (kind)
                {
                    case "profile":
                        var name = root.GetProperty("name").GetString();
                        if (validateCopy && string.IsNullOrWhiteSpace(name))
                        {
                            throw new FormatException("missing profile name");
                        }

                        _profileName = name ?? _profileName;

                        break;
                    case "prefix":
                        _prefix = PrefixHashes.FromJson(root.GetProperty("prefix"));

                        break;
                    case "mode":
                        var recorded = root.GetProperty("mode").GetString();
                        if (AgentModes.TryParse(recorded, out var parsed))
                        {
                            _mode = parsed.ToWire();
                        }
                        else if (validateCopy)
                        {
                            throw new FormatException("invalid mode");
                        }

                        break;
                    case "baseline":
                        var tree = root.GetProperty("tree");
                        if (tree.ValueKind == JsonValueKind.String && IsTreeId(tree.GetString()))
                        {
                            _baselineTree ??= tree.GetString();
                        }
                        else if (validateCopy)
                        {
                            throw new FormatException("invalid baseline");
                        }

                        break;
                    case "goal":
                        var condition = root.GetProperty("condition");
                        _goal = condition.ValueKind switch
                        {
                            JsonValueKind.String => condition.GetString(),
                            JsonValueKind.Null => null,
                            _ => throw new FormatException("goal condition is neither a string nor null")
                        };

                        break;
                    case "copy":
                        _pendingCopy = true;
                        break;
                    case "turnInterrupted":
                        Events?.Interrupted.Add(_units.Count);
                        break;
                    case "dirs":
                        _additionalDirectories = ReadDirs(root.GetProperty("dirs"));
                        Events?.RecordDirectories(_units.Count, _additionalDirectories);
                        _directoryHistory.UnionWith(_additionalDirectories);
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

        // The normal reader accepts some older, ambiguous tool histories. Never republish one.
        private void ValidateCopyMessage(ChatMessage message, int lineNumber)
        {
            if (message.Contents.Count == 0)
            {
                throw new SessionCorruptException(path, lineNumber, "empty message");
            }

            // An unanswered prompt can be followed by another prompt. An assistant can only
            // answer a prompt or continue a completed tool batch, never a previous final reply.
            if (message.Role == ChatRole.Assistant &&
                (_units.Count == 0 || _units[^1] is AssistantExchangeUnit { FunctionResults.Count: 0 }))
            {
                throw new SessionCorruptException(path, lineNumber, "assistant without a pending prompt");
            }

            foreach (var content in message.Contents)
            {
                if (content is null or FunctionResultContent { Result: null } || (content is FunctionResultContent) != (message.Role == ChatRole.Tool))
                {
                    throw new SessionCorruptException(path, lineNumber, "invalid message content");
                }

                if (content is FunctionCallContent call && (message.Role != ChatRole.Assistant ||
                    string.IsNullOrWhiteSpace(call.CallId) || string.IsNullOrWhiteSpace(call.Name) || !_seenCallIds.Add(call.CallId)))
                {
                    throw new SessionCorruptException(path, lineNumber, "invalid or duplicate tool call");
                }
            }

            if (message.Role == ChatRole.User && string.IsNullOrWhiteSpace(message.Text))
            {
                throw new SessionCorruptException(path, lineNumber, "missing user prompt");
            }
        }

        private void ReadMessageLine(LineBounds line, int lineNumber, ChatMessage message)
        {
            if (validateCopy)
            {
                ValidateCopyMessage(message, lineNumber);
            }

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

        private ChatMessage ReadMessage(LineBounds line, int lineNumber, LineShape shape, JsonElement root)
        {
            try
            {
                if (validateCopy)
                {
                    return root.GetProperty("msg"u8).Deserialize(_messageType) ?? throw new JsonException("null message");
                }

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
            _pendingCopy = false;
            _dirsAnnounced = true;
            GoodEnd = line.End;
        }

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

        private void AddToolMessage(ChatMessage message, LineBounds line, int lineNumber)
        {
            if (_pendingAssistant == null)
            {
                throw new SessionCorruptException(path, lineNumber, "tool message without an assistant message");
            }

            _pendingResults!.Add(message);
            foreach (var result in message.Contents.OfType<FunctionResultContent>())
            {
                if (!_pendingCalls!.Remove(result.CallId) && validateCopy)
                {
                    throw new SessionCorruptException(path, lineNumber, "unexpected or duplicate tool result");
                }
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

    private readonly record struct LineBounds(int Start, int Length, int End, bool Terminated);
}
