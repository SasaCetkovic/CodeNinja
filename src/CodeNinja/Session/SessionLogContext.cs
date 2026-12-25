using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Session;

/// <summary>
///     MCP stderr readers and late hooks can retain the log scope after disposal. Their writes must still reach
///     the file without keeping a handle open after the session ends.
/// </summary>
public sealed class SessionLogContext : IDiagnosticsSink, IDisposable
{
    public const int MaxBuffered = 1000;

    private readonly List<Entry> _buffer = [];
    private readonly Lock _lock = new();

    // Resuming a previously bound session must not repeat records already written to its file.
    private readonly Dictionary<string, HashSet<string>> _onceKeysByFile = new(ProjectPaths.Comparer);
    private DiagnosticsLog? _log;
    private int _onceRecordsSeen;
    private HashSet<string> _onceKeys = new(StringComparer.Ordinal);

    public string? SessionId
    {
        get
        {
            lock (_lock)
            {
                return _log?.SessionId;
            }
        }
    }

    public string? FilePath
    {
        get
        {
            lock (_lock)
            {
                return _log?.FilePath;
            }
        }
    }

    public int OncePerLogRecordsSeen
    {
        get
        {
            lock (_lock)
            {
                return _onceRecordsSeen;
            }
        }
    }

    internal bool IsDisposed { get; private set; }

    public void Dispose()
    {
        lock (_lock)
        {
            IsDisposed = true;
            _log?.Dispose();
        }
    }

    public void Write(string kind, JsonObject fields)
    {
        Write(new Entry(kind, fields, null));
    }

    public void Write(string kind, IDiagnosticFields fields)
    {
        Write(new Entry(kind, null, fields));
    }

    public static SessionLogContext Bound(string sessionFolder, string sessionId)
    {
        var context = new SessionLogContext();
        context.Bind(sessionFolder, sessionId);

        return context;
    }

    /// <summary>A deferred bind can race REPL shutdown, so it must be safe after disposal.</summary>
    public void Bind(string sessionFolder, string sessionId)
    {
        var log = new DiagnosticsLog(sessionFolder, sessionId);
        lock (_lock)
        {
            var previous = _log;
            if (previous is not null && ProjectPaths.Comparer.Equals(Path.GetFullPath(previous.FilePath), Path.GetFullPath(log.FilePath)))
            {
                return;
            }

            var key = Path.GetFullPath(log.FilePath);
            if (_onceKeysByFile.TryGetValue(key, out var existing))
            {
                // Records buffered before the first bind count for the file they drain into.
                if (previous is null)
                {
                    existing.UnionWith(_onceKeys);
                }

                _onceKeys = existing;
            }
            else
            {
                if (previous is not null)
                {
                    _onceKeys = new HashSet<string>(StringComparer.Ordinal);
                }

                _onceKeysByFile[key] = _onceKeys;
            }

            _log = log;
            foreach (var entry in _buffer)
            {
                Append(log, entry);
            }

            _buffer.Clear();
            previous?.Dispose();
            if (IsDisposed)
            {
                // The owner is gone: nothing would close this file later.
                log.Dispose();
            }
        }
    }

    public static SessionLogContext? Innermost(IExternalScopeProvider? scopes)
    {
        if (scopes is null)
        {
            return null;
        }

        var innermost = new StrongBox<SessionLogContext?>();

        // Scopes are visited outermost first, so the last context seen is the innermost one.
        scopes.ForEachScope(static (scope, box) =>
        {
            if (scope is SessionLogContext context)
            {
                box.Value = context;
            }
        }, innermost);

        return innermost.Value;
    }

    private void Write(Entry entry)
    {
        try
        {
            lock (_lock)
            {
                var once = entry.Record as IOncePerLogFields;
                if (once is not null)
                {
                    _onceRecordsSeen++;
                }

                if (_log is null && _buffer.Count >= MaxBuffered)
                {
                    // Dropped before the once-key check: a dropped record must not use up its key.
                    return;
                }

                if (once is not null && !_onceKeys.Add(entry.Kind + "\n" + once.OncePerLogKey))
                {
                    return;
                }

                if (_log is { } log)
                {
                    Append(log, entry);
                }
                else
                {
                    _buffer.Add(entry);
                }
            }
        }
        catch
        {
            // Diagnostics never break a turn.
        }
    }

    private static void Append(DiagnosticsLog log, Entry entry)
    {
        if (entry.Record is { } record)
        {
            log.Write(entry.Kind, record);
        }
        else
        {
            log.Write(entry.Kind, entry.Fields!);
        }
    }

    private readonly record struct Entry(string Kind, JsonObject? Fields, IDiagnosticFields? Record);
}
