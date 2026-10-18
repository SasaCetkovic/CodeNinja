using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Session;

/// <summary>
///     Which session log a diagnostics event belongs to, carried as the state of a log scope
///     (<c>logger.BeginScope(context)</c>): <see cref="SessionLogProvider" /> writes each event to the innermost context of
///     the scopes it was logged in. A context is a plain object, never a logger. Unbound, it buffers lines in order;
///     bound to a session, it owns that session's <see cref="DiagnosticsLog" /> and writes to it. The buffer keeps at most
///     <see cref="MaxBuffered" /> lines, dropping later ones, and its lines are lost when no session ever binds. Binding drains the
///     buffer into the file, and binding again (a resume, a handoff or a new session) switches the file and closes the
///     old one. An <see cref="IOncePerLogFields" /> record (MCP stderr) is kept once per key per log file, across the
///     buffer and every bind: buffered records count for the first file they drain into, and a file bound again keeps
///     its own set; a record the full buffer drops does not use up its key. After <see cref="Dispose" /> the file is
///     closed, but work started inside the session (an MCP server's stderr reader, a late hook) may still hold the context
///     through its log scope, and each line it writes reopens the file, appends and closes it, without a cap: capping
///     would lose lines that reach the file today. A bind after <see cref="Dispose" /> drains the buffer and closes the
///     new file at once, so no handle outlives the owner.
/// </summary>
/// <remarks>Every member is thread-safe; diagnostics never break a turn, so a failing write is swallowed.</remarks>
public sealed class SessionLogContext : IDiagnosticsSink, IDisposable
{
    /// <summary>How many lines the context buffers before a session binds it; later ones are dropped.</summary>
    public const int MaxBuffered = 1000;

    private readonly List<Entry> _buffer = [];
    private readonly Lock _lock = new();

    // The once-per-log keys of each file bound so far, by path; _onceKeys is the current file's (or the buffer's) set.
    private readonly Dictionary<string, HashSet<string>> _onceKeysByFile = new(ProjectPaths.Comparer);
    private DiagnosticsLog? _log;
    private int _onceRecordsSeen;
    private HashSet<string> _onceKeys = new(StringComparer.Ordinal);

    /// <summary>The bound session's id; null while unbound.</summary>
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

    /// <summary>The bound session's log file; null while unbound.</summary>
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

    /// <summary>
    ///     Every once-per-log record written to this context (a test seam): logged, left out as a repeat, or dropped by
    ///     the full buffer.
    /// </summary>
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

    /// <summary>Whether <see cref="Dispose" /> has run (a test seam for who owns the context).</summary>
    internal bool IsDisposed { get; private set; }

    /// <summary>
    ///     Closes the bound log's file; later lines still reach it, opening it for each line (see the class remarks), and a
    ///     later <see cref="Bind" /> leaves no file open.
    /// </summary>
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

    /// <summary>A context bound to <c>&lt;sessionFolder&gt;/&lt;sessionId&gt;.log.jsonl</c> from the start, such as a child's.</summary>
    public static SessionLogContext Bound(string sessionFolder, string sessionId)
    {
        var context = new SessionLogContext();
        context.Bind(sessionFolder, sessionId);

        return context;
    }

    /// <summary>
    ///     Binds the context to <c>&lt;sessionFolder&gt;/&lt;sessionId&gt;.log.jsonl</c>: the buffered lines drain into it in
    ///     order, and the file bound before, if another, is closed. Binding the file already bound changes nothing. After
    ///     <see cref="Dispose" /> (a deferred bind racing the REPL's shutdown) the new file is closed as soon as the buffer
    ///     has drained; later lines still reach it, opening it for each line.
    /// </summary>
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

    /// <summary>
    ///     The innermost <see cref="SessionLogContext" /> among <paramref name="scopes" />' current scopes, the one an event
    ///     logged now belongs to; null when no scope holds one.
    /// </summary>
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
