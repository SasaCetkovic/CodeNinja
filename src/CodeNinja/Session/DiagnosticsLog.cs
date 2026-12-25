using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Session;

/// <summary>
///     On Unix, .NET opens <see cref="FileMode.Append" /> streams without <c>O_APPEND</c>. Each session binding has
///     its own stream, so the seek, write and flush must share a per-file lock to avoid overwriting lines.
/// </summary>
public sealed class DiagnosticsLog : IDiagnosticsSink, IDisposable
{
    private static readonly ConcurrentDictionary<string, Lock> _fileLocks = new(ProjectPaths.Comparer);

    private readonly Lock _lock;
    private readonly string _sessionFolder;
    private readonly string _sessionId;
    private bool _disposed;
    private FileStream? _stream;

    public DiagnosticsLog(string sessionFolder, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _sessionFolder = sessionFolder;
        _sessionId = sessionId;
        FilePath = Path.Combine(_sessionFolder, _sessionId + ".log.jsonl");
        _lock = _fileLocks.GetOrAdd(Path.GetFullPath(FilePath), static _ => new Lock());
    }

    public string FilePath { get; }

    public string SessionId => _sessionId;

    /// <summary>Writes are still allowed after disposal.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _stream?.Dispose();
            }
            catch
            {
                // Diagnostics never break a turn.
            }

            _stream = null;
        }
    }

    public void Write(string kind, JsonObject fields)
    {
        Write(kind, () => fields);
    }

    public void Write(string kind, IDiagnosticFields fields)
    {
        // A method group would dereference null before Write can catch the exception.
        Write(kind, () => fields.ToJsonObject());
    }

    private void Write(string kind, Func<JsonObject> fields)
    {
        try
        {
            var line = Line(kind, fields());
            lock (_lock)
            {
                if (_disposed)
                {
                    using var once = Open();
                    Append(once, line.WrittenSpan);

                    return;
                }

                try
                {
                    // An open stream can still point at an unlinked file.
                    if (_stream is not null && !File.Exists(FilePath))
                    {
                        _stream.Dispose();
                        _stream = null;
                    }

                    _stream ??= Open();
                    Append(_stream, line.WrittenSpan);
                }
                catch
                {
                    // Reopen on the next write, for example after the folder was removed and created again.
                    _stream?.Dispose();
                    _stream = null;

                    throw;
                }
            }
        }
        catch
        {
            // Diagnostics never break a turn.
        }
    }

    private ArrayBufferWriter<byte> Line(string kind, JsonObject fields)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("ts", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("session", _sessionId);
            writer.WriteString("kind", kind);

            foreach (var (name, value) in fields)
            {
                if (name is not ("ts" or "session" or "kind"))
                {
                    writer.WritePropertyName(name);
                    if (value is null)
                    {
                        writer.WriteNullValue();
                    }
                    else
                    {
                        value.WriteTo(writer);
                    }
                }
            }

            writer.WriteEndObject();
        }

        buffer.Write("\n"u8);

        return buffer;
    }

    private FileStream Open()
    {
        Directory.CreateDirectory(_sessionFolder);

        return new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    private static void Append(FileStream stream, ReadOnlySpan<byte> line)
    {
        stream.Seek(0, SeekOrigin.End);
        stream.Write(line);
        stream.Flush();
    }
}
