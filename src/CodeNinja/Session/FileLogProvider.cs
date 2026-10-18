using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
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
///     Entries logged before the settings are applied are held, at most <see cref="MaxHeld" />, and written once
///     <c>logging.file</c> is known, as its levels allow, or dropped when there is no file; an entry that was on its way
///     while the settings were applied is checked against them again. Writes are serialized, in the process by a lock and
///     across processes (a sub-agent's CLI may share the file) by an advisory lock on the file, and each line is flushed;
///     a line that cannot take the file lock soon is dropped. On Unix a new file is readable by its owner only (it holds
///     prompts and model text) and new folders are the owner's alone. Every failure is swallowed.
/// </summary>
public sealed class FileLogProvider : ILoggerProvider, ISupportExternalScope
{
    /// <summary>How many entries are held before the settings are applied; later ones are dropped.</summary>
    public const int MaxHeld = 1000;

    // The byte the advisory lock covers: far past any real end of file, so readers of the log are never blocked.
    private const long _LockOffset = long.MaxValue - 1;
    private const int _LockAttempts = 50;
    private const UnixFileMode _FileMode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode _FolderMode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly List<Held> _held = [];
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new(StringComparer.Ordinal);
    private readonly FileLogOptions _options;
    private int _heldCount;
    private IExternalScopeProvider? _scopes;
    private FileStream? _stream;
    private string? _streamPath;

    public FileLogProvider(FileLogOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Configured += WriteHeld;
    }

    public ILogger CreateLogger(string categoryName)
    {
        return _loggers.GetOrAdd(categoryName, static (name, provider) => new FileLogger(provider, name), this);
    }

    public void Dispose()
    {
        _options.Configured -= WriteHeld;
        lock (_lock)
        {
            _held.Clear();
            Volatile.Write(ref _heldCount, 0);
            CloseStream();
        }
    }

    public void SetScopeProvider(IExternalScopeProvider scopeProvider)
    {
        _scopes = scopeProvider;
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

            var line = Line(category, level, eventId, state, exception, formatter);
            lock (_lock)
            {
                if (!_options.IsConfigured)
                {
                    if (_held.Count < MaxHeld)
                    {
                        _held.Add(new Held(category, level, line));
                        Volatile.Write(ref _heldCount, _held.Count);
                    }

                    return;
                }

                WriteHeldLocked();

                // The factory chose this entry by the rules it had when it was logged, which can be those before the settings.
                if (_options.Allows(category, level))
                {
                    Append(line);
                }
            }
        }
        catch
        {
            // The log never breaks a turn.
        }
    }

    private byte[] Line<TState>(string category, LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("ts", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("level", LoggingSettings.Levels[(int)level]);
            writer.WriteString("category", category);
            writer.WriteNumber("eventId", eventId.Id);
            writer.WriteString("event", eventId.Name);
            writer.WriteString("session", SessionLogContext.Innermost(_scopes)?.SessionId);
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
        foreach (var (category, level, line) in held)
        {
            if (_options.Allows(category, level))
            {
                Append(line);
            }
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
                _stream = Open(path);
                _streamPath = path;
            }

            // Not FileMode.Append: .NET does not open it with O_APPEND on Unix. Each writer, in any process, takes the lock,
            // then writes at the end of the file as it is then, so no line overwrites or splits another.
            if (!TryLock(_stream))
            {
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
            CloseStream();
        }
    }

    private static FileStream Open(string path)
    {
        CreateFolders(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = _FileMode0600;
        }

        return new FileStream(path, options);
    }

    /// <summary>Creates the missing folders of <paramref name="folder" />; on Unix each is the owner's alone.</summary>
    private static void CreateFolders(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);

            return;
        }

        var missing = new Stack<string>();
        for (var current = folder; !string.IsNullOrEmpty(current) && !Directory.Exists(current); current = Path.GetDirectoryName(current))
        {
            missing.Push(current);
        }

        // Directory.CreateDirectory(path, mode) gives only the last folder the mode, so each is created on its own.
        while (missing.TryPop(out var created))
        {
            Directory.CreateDirectory(created, _FolderMode0700);
        }
    }

    /// <summary>
    ///     Takes the advisory lock, retrying briefly while another writer holds it; false when it stays taken. Where file
    ///     locks are not supported (macOS), the line is written without one.
    /// </summary>
    private static bool TryLock(FileStream stream)
    {
        if (OperatingSystem.IsMacOS())
        {
            return true;
        }

        for (var attempt = 0; attempt < _LockAttempts; attempt++)
        {
            try
            {
                stream.Lock(_LockOffset, 1);

                return true;
            }
            catch (PlatformNotSupportedException)
            {
                return true;
            }
            catch (IOException)
            {
                Thread.Sleep(2);
            }
        }

        return false;
    }

    private static void Unlock(FileStream stream)
    {
        if (OperatingSystem.IsMacOS())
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

    private readonly record struct Held(string Category, LogLevel Level, byte[] Line);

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
