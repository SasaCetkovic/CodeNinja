using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using CodeNinja.Config;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Session;

/// <summary>
///     The operator log (<c>logging.file</c>): appends one JSON object per entry the logger factory's filter rules for it
///     let through (the levels of <see cref="FileLogOptions" />),
///     <c>{ts, level, category, eventId, event, session, message, fields, exception}</c>. <c>event</c> is the event name or
///     null, <c>session</c> the session id of the innermost <see cref="SessionLogContext" /> scope or null, <c>message</c>
///     the formatted message, <c>fields</c> the state's pairs as the session log maps them, a single record expanded
///     (<see cref="DiagnosticState.Fields{TState}" />), and <c>exception</c> its <see cref="Exception.ToString" /> or null.
///     An <see cref="IOncePerLogFields" /> record (MCP stderr) is written once per session (or once outside any) per event
///     and key for the life of the provider, as the session log keeps it once per file. Entries logged before the settings
///     are applied are held unformatted, at most <see cref="MaxHeld" />, and formatted and written once <c>logging.file</c>
///     is known, as its levels allow, or dropped without being formatted when there is no file; an entry that was on its
///     way while the settings were applied is checked against them again. A line is formatted on the caller's thread and
///     queued (at most <see cref="QueueCapacity" />; later ones are dropped while the queue is full) for one background
///     writer, which appends and flushes each line under an advisory lock on the file (a sub-agent's CLI may share it),
///     so a held lock never stalls the caller; a line that cannot take the lock within about a tenth of a second is
///     dropped, and when a filesystem has no file locks (every attempt fails for another reason than a held lock) the
///     writer goes on without one, as it does on macOS. Disposing waits a bounded time for the queue to drain. Every
///     failure is swallowed.
/// </summary>
public sealed class FileLogProvider : ILoggerProvider, ISupportExternalScope
{
    /// <summary>How many entries are held before the settings are applied; later ones are dropped.</summary>
    public const int MaxHeld = 1000;

    /// <summary>How many formatted lines wait for the writer; while the queue is full, a new line is dropped.</summary>
    public const int QueueCapacity = 4096;

    /// <summary>How long <see cref="Dispose" /> waits for the writer to drain the queue.</summary>
    public static readonly TimeSpan DisposeDrainWait = TimeSpan.FromSeconds(1);

    // The byte the advisory lock covers: far past any real end of file, so readers of the log are never blocked.
    private const long _LockOffset = long.MaxValue - 1;
    private const int _LockAttempts = 50;

    private readonly List<Held> _held = [];
    private readonly Lock _lock = new();
    private readonly Action<FileStream> _lockFile;
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _onceKeys = new(StringComparer.Ordinal);
    private readonly FileLogOptions _options;
    private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private int _heldCount;
    private int _linesDropped;
    private int _linesFormatted;
    private int _linesQueued;
    private bool _lockUnsupported;
    private IExternalScopeProvider? _scopes;
    private FileStream? _stream;
    private string? _streamPath;
    private Task? _writer;

    public FileLogProvider(FileLogOptions options) : this(options, LockRegion)
    {
    }

    /// <summary>A provider whose advisory lock is <paramref name="lockFile" /> (a test seam for a failing lock).</summary>
    internal FileLogProvider(FileLogOptions options, Action<FileStream> lockFile)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _lockFile = lockFile;
        _options.Configured += WriteHeld;
    }

    /// <summary>Whether the writer found the file's filesystem without lock support and writes without one (a test seam).</summary>
    internal bool LockUnsupported => Volatile.Read(ref _lockUnsupported);

    /// <summary>How many lines were formatted to JSON (a test seam: a held entry is formatted only once a file is known).</summary>
    internal int LinesFormatted => Volatile.Read(ref _linesFormatted);

    /// <summary>How many queued lines the writer dropped, for a full queue or a lock it could not take (a test seam).</summary>
    internal int LinesDropped => Volatile.Read(ref _linesDropped);

    public ILogger CreateLogger(string categoryName)
    {
        return _loggers.GetOrAdd(categoryName, static (name, provider) => new FileLogger(provider, name), this);
    }

    public void Dispose()
    {
        _options.Configured -= WriteHeld;
        Task? writer;
        lock (_lock)
        {
            _held.Clear();
            Volatile.Write(ref _heldCount, 0);
            _queue.Writer.TryComplete();
            writer = _writer;
        }

        try
        {
            writer?.Wait(DisposeDrainWait);
        }
        catch
        {
            // The writer closes the stream itself when it ends; a stuck lock does not hold the process.
        }
    }

    public void SetScopeProvider(IExternalScopeProvider scopeProvider)
    {
        _scopes = scopeProvider;
    }

    /// <summary>
    ///     Waits until every queued line is written or dropped, at most <paramref name="timeout" />; whether the queue
    ///     was drained (a test seam).
    /// </summary>
    internal bool WaitUntilIdle(TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Volatile.Read(ref _linesQueued) > 0)
        {
            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            Thread.Sleep(1);
        }

        return true;
    }

    private void Write<TState>(string category, LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try
        {
            // Once the hold is full, an entry before the settings is dropped without being formatted.
            if (level == LogLevel.None || !_options.IsConfigured && Volatile.Read(ref _heldCount) >= MaxHeld)
            {
                return;
            }

            // The scope is the caller's, so the session is read now, also for a held entry.
            var session = SessionLogContext.Innermost(_scopes)?.SessionId;
            var onceKey = OnceKey(session, eventId, state);
            var timestamp = DateTime.UtcNow;
            lock (_lock)
            {
                if (!_options.IsConfigured)
                {
                    if (_held.Count < MaxHeld && (onceKey is null || _onceKeys.Add(onceKey)))
                    {
                        _held.Add(new Held(category, level, () => Line(timestamp, category, level, eventId, session, state, exception, formatter)));
                        Volatile.Write(ref _heldCount, _held.Count);
                    }

                    return;
                }

                WriteHeldLocked();

                // The factory chose this entry by the rules it had when it was logged, which can be those before the settings.
                if (_options.Allows(category, level) && (onceKey is null || _onceKeys.Add(onceKey)))
                {
                    Enqueue(Line(timestamp, category, level, eventId, session, state, exception, formatter));
                }
            }
        }
        catch
        {
            // The log never breaks a turn.
        }
    }

    /// <summary>The de-duplication key of a state that is one <see cref="IOncePerLogFields" /> record; null for any other.</summary>
    private static string? OnceKey<TState>(string? session, EventId eventId, TState state)
    {
        if (state is not IReadOnlyList<KeyValuePair<string, object?>> pairs)
        {
            return null;
        }

        IOncePerLogFields? once = null;
        foreach (var pair in pairs)
        {
            if (pair.Value is IOncePerLogFields record)
            {
                once = record;
            }
            else if (pair.Key != "{OriginalFormat}")
            {
                return null;
            }
        }

        return once is null ? null : session + "\n" + eventId.Name + "\n" + once.OncePerLogKey;
    }

    private byte[] Line<TState>(DateTime timestamp, string category, LogLevel level, EventId eventId, string? session, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Interlocked.Increment(ref _linesFormatted);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("ts", timestamp.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("level", LoggingSettings.Levels[(int)level]);
            writer.WriteString("category", category);
            writer.WriteNumber("eventId", eventId.Id);
            writer.WriteString("event", eventId.Name);
            writer.WriteString("session", session);
            writer.WriteString("message", formatter(state, exception));
            writer.WritePropertyName("fields");
            DiagnosticState.Fields(state).WriteTo(writer);
            writer.WriteString("exception", exception?.ToString());
            writer.WriteEndObject();
        }

        buffer.Write("\n"u8);

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Writes the held entries the settings enable, once they are applied, and drops the others.</summary>
    private void WriteHeld()
    {
        try
        {
            lock (_lock)
            {
                WriteHeldLocked();
            }
        }
        catch
        {
            // The log never breaks a turn.
        }
    }

    private void WriteHeldLocked()
    {
        if (_held.Count == 0)
        {
            return;
        }

        var held = _held.ToArray();
        _held.Clear();
        Volatile.Write(ref _heldCount, 0);
        if (_options.FilePath is null)
        {
            // No file: nothing is formatted.
            return;
        }

        foreach (var (category, level, format) in held)
        {
            if (_options.Allows(category, level))
            {
                Enqueue(format());
            }
        }
    }

    /// <summary>Queues one line for the writer, starting it on the first line; a full queue drops the line.</summary>
    private void Enqueue(byte[] line)
    {
        Interlocked.Increment(ref _linesQueued);
        if (!_queue.Writer.TryWrite(line))
        {
            Interlocked.Decrement(ref _linesQueued);
            Interlocked.Increment(ref _linesDropped);

            return;
        }

        if (_writer is null)
        {
            _writer = StartWriter();
        }
    }

    /// <summary>Starts the writer without the caller's execution context: it never logs, so no scope need flow into it.</summary>
    private Task StartWriter()
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return Task.Run(DrainAsync);
        }

        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(DrainAsync);
        }
    }

    /// <summary>The writer: appends each queued line in order, then closes the file when the queue is completed.</summary>
    private async Task DrainAsync()
    {
        try
        {
            await foreach (var line in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                Append(line);
                Interlocked.Decrement(ref _linesQueued);
            }
        }
        catch
        {
            // The log never breaks a turn.
        }
        finally
        {
            CloseStream();
        }
    }

    /// <summary>Appends one line at the end of the file, creating the file and its folders; a failure drops the line.</summary>
    private void Append(byte[] line)
    {
        var path = _options.FilePath;
        if (path is null)
        {
            return;
        }

        try
        {
            if (_stream is null || _streamPath != path || !File.Exists(path))
            {
                CloseStream();
                _stream = FileLogFile.Open(path);
                _streamPath = path;
            }

            // Not FileMode.Append: .NET does not open it with O_APPEND on Unix. Each writer, in any process, takes the lock,
            // then writes at the end of the file as it is then, so no line overwrites or splits another.
            if (!TryLock(_stream))
            {
                Interlocked.Increment(ref _linesDropped);

                return;
            }

            try
            {
                _stream.Seek(0, SeekOrigin.End);
                _stream.Write(line);
                _stream.Flush();
            }
            finally
            {
                Unlock(_stream);
            }
        }
        catch
        {
            // Reopen on the next line, for example after the folder was removed.
            Interlocked.Increment(ref _linesDropped);
            CloseStream();
        }
    }

    /// <summary>
    ///     Takes the advisory lock, retrying briefly while another writer holds it; false when it stays taken. Where file
    ///     locks are not supported (macOS, or a filesystem whose every attempt fails for another reason than a held lock),
    ///     the line is written without one, and so is every later line.
    /// </summary>
    private bool TryLock(FileStream stream)
    {
        if (OperatingSystem.IsMacOS() || _lockUnsupported)
        {
            return true;
        }

        var busy = false;
        for (var attempt = 0; attempt < _LockAttempts; attempt++)
        {
            try
            {
                _lockFile(stream);

                return true;
            }
            catch (PlatformNotSupportedException)
            {
                Volatile.Write(ref _lockUnsupported, true);

                return true;
            }
            catch (IOException ex)
            {
                busy |= IsHeldByAnother(ex);
                Thread.Sleep(2);
            }
        }

        if (!busy)
        {
            // A full round failed without the lock ever being reported as held: the filesystem has no file locks.
            Volatile.Write(ref _lockUnsupported, true);
        }

        return false;
    }

    /// <summary>Takes the advisory lock on the byte at <see cref="_LockOffset" />, which .NET has no way to do on macOS.</summary>
    private static void LockRegion(FileStream stream)
    {
        if (OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException();
        }

        stream.Lock(_LockOffset, 1);
    }

    /// <summary>
    ///     Whether <paramref name="ex" /> says another process holds the lock, which .NET reports with the OS error as
    ///     <see cref="Exception.HResult" />: <c>EAGAIN</c>/<c>EWOULDBLOCK</c> or <c>EACCES</c> on Unix (11 or 13 on Linux,
    ///     35 or 13 on the BSDs), <c>ERROR_SHARING_VIOLATION</c> or <c>ERROR_LOCK_VIOLATION</c> (32 or 33) on Windows.
    ///     Any other error means the file has no lock support.
    /// </summary>
    private static bool IsHeldByAnother(IOException ex)
    {
        return OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is 32 or 33 : ex.HResult is 11 or 13 or 35;
    }

    private void Unlock(FileStream stream)
    {
        if (OperatingSystem.IsMacOS() || _lockUnsupported)
        {
            return;
        }

        try
        {
            stream.Unlock(_LockOffset, 1);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or IOException)
        {
            // Not locked (no support), or released with the handle.
        }
    }

    private void CloseStream()
    {
        try
        {
            _stream?.Dispose();
        }
        catch
        {
            // The log never breaks a turn.
        }

        _stream = null;
        _streamPath = null;
    }

    /// <summary>An entry held before the settings: formatted only once a file is known.</summary>
    private readonly record struct Held(string Category, LogLevel Level, Func<byte[]> Format);

    private sealed class FileLogger(FileLogProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return provider._scopes?.Push(state);
        }

        // The factory's filter rules choose the levels (CodeNinjaLogging).
        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel != LogLevel.None;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            provider.Write(category, logLevel, eventId, state, exception, formatter);
        }
    }
}
