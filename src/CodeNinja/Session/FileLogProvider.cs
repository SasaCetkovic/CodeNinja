using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Session;

/// <summary>
///     A sub-agent's CLI may hold the log file lock. A bounded background queue lets us drop lines rather than
///     stall the caller or let the backlog grow without limit.
/// </summary>
public sealed class FileLogProvider : ILoggerProvider, ISupportExternalScope
{
    public const int MaxHeld = 1000;

    public const int QueueCapacity = 4096;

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
    // TryWrite never waits. Wait mode makes it return false on a full queue so Enqueue can count the drop.
    private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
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
        // Only the real byte-range lock is unavailable on macOS, not an injected one.
        _lockUnsupported = OperatingSystem.IsMacOS();
    }

    // Inject the lock so tests can simulate failures.
    internal FileLogProvider(FileLogOptions options, Action<FileStream> lockFile)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _lockFile = lockFile;
        _options.Configured += WriteHeld;
    }

    internal bool LockUnsupported => Volatile.Read(ref _lockUnsupported);

    internal int LinesFormatted => Volatile.Read(ref _linesFormatted);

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

    /// <summary>The writer never logs, so it need not retain the caller's log scope.</summary>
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

            // FileMode.Append lacks O_APPEND on Unix. Lock before seeking so concurrent writers cannot overwrite lines.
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

    private bool TryLock(FileStream stream)
    {
        if (_lockUnsupported)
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

    /// <summary>.NET does not support byte-range locks on macOS.</summary>
    private static void LockRegion(FileStream stream)
    {
        if (OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException();
        }

        stream.Lock(_LockOffset, 1);
    }

    /// <summary>
    ///     .NET reports lock contention as the OS error in HResult: sharing or lock violation on Windows (32/33),
    ///     EAGAIN/EWOULDBLOCK (11 on Linux, 35 on BSD) or EACCES (13) on Unix.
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

    /// <summary>Defer formatting because settings may disable file logging or filter out this entry.</summary>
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
