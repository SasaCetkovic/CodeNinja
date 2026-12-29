using CodeNinja.Search;

namespace CodeNinja.Lsp;

public sealed class LspManager : IAsyncDisposable
{
    private static readonly TimeSpan _shutdownBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _disposeBound = TimeSpan.FromSeconds(3);

    private readonly Func<string, string?> _findExecutable;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _lock = new();
    private readonly string _projectRoot;
    private readonly IReadOnlyDictionary<string, LspServerDefinition> _byExtension;
    private readonly Dictionary<(string Id, string Root), ServerEntry> _servers = [];
    private readonly HashSet<(string Id, string Root)> _stopping = [];
    private readonly LspTimings _timings;
    private bool _disposed;
    private long _useOrder;

    private sealed class ServerEntry((string Id, string Root) key, Task<LspServer> start)
    {
        public (string Id, string Root) Key { get; } = key;
        public Task<LspServer> Start { get; } = start;
        public int Users { get; set; }
        public long LastUsed { get; set; }
    }

    private readonly struct Lease(LspManager manager, ServerEntry entry) : IDisposable
    {
        public Task<LspServer> Start => entry.Start;

        public void Dispose()
        {
            lock (manager._lock)
            {
                entry.Users--;
                entry.LastUsed = ++manager._useOrder;
            }
        }
    }

    public LspManager(string projectRoot, LspSettings? settings, Func<string, string?>? findExecutable = null, LspTimings? timings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        _byExtension = LspServers.Resolve(settings);
        SupportedFiles = settings?.Servers?.Values.Any(s => s.LanguageIds is not null) == true
            ? $"files with extensions {string.Join(", ", _byExtension.Keys.Order(StringComparer.OrdinalIgnoreCase))}"
            : $"{LspServers.SupportedLanguages} files";
        TimeoutSeconds = settings?.Timeout ?? LspSettings.DefaultTimeout;
        _findExecutable = findExecutable ?? (name => ExecutableSearch.FindOnPath(name, tryPathExtensions: true));
        _timings = timings ?? LspTimings.Default;
    }

    public string SupportedFiles { get; }
    public int TimeoutSeconds { get; }
    internal int ServerLimit { get; init; } = 8;

    // CancellationTokenSource timers accept at most UInt32.MaxValue - 1 milliseconds.
    private TimeSpan Timeout => TimeSpan.FromMilliseconds(Math.Min(TimeoutSeconds * 1000L, uint.MaxValue - 1L));

    public async ValueTask DisposeAsync()
    {
        Task<LspServer>[] starts;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            starts = _servers.Values.Select(entry => entry.Start).ToArray();
            _servers.Clear();
        }

        await _lifetime.CancelAsync();
        try
        {
            await Task.WhenAll(starts.Select(ShutdownAsync)).WaitAsync(_disposeBound);
        }
        catch (TimeoutException)
        {
            // Each shutdown kills its process at the end of its own budget; nothing is left to wait for.
        }

        _lifetime.Dispose();
    }

    public LspServerDefinition? ServerFor(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return _byExtension.GetValueOrDefault(Path.GetExtension(path));
    }

    public async Task<string> RunAsync(
        LspServerDefinition server,
        string filePath,
        string operation,
        string capability,
        Func<LspServer, CancellationToken, Task<string>> run,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(run);

        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(Timeout);
        LspServer? started = null;
        var loading = false;
        try
        {
            using var lease = Acquire(server, filePath, bound.Token);
            started = await lease.Start.WaitAsync(bound.Token);

            if (!started.Supports(capability))
            {
                return $"error: the {server.Language} language server ({server.Command}) does not support {operation}";
            }

            await started.SyncAsync(filePath, bound.Token);
            loading = true;
            await started.WaitUntilReadyAsync(bound.Token);
            loading = false;

            return await run(started, bound.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && bound.IsCancellationRequested)
        {
            if (!loading)
            {
                return $"error: the {server.Language} language server did not answer within {TimeoutSeconds} s";
            }

            return started?.LoadingTitle is { Length: > 0 } title
                ? $"error: the {server.Language} language server is still loading the project ({DisplayText.OneLine(title)})"
                : $"error: the {server.Language} language server is still loading the project";
        }
        catch (LspException ex)
        {
            return "error: " + ex.Message;
        }
        catch (SearchException ex)
        {
            return $"error: repository discovery failed: {ex.Message}";
        }
    }

    private string WorkspaceRoot(LspServerDefinition definition, string filePath, CancellationToken cancellationToken)
    {
        if (definition.RootMarkers is not { Count: > 0 }) return _projectRoot;

        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath, _projectRoot));
        // GetRelativePath folds case on macOS, even on case-sensitive volumes. Don't accept a differently cased sibling.
        if (directory is null || !directory.StartsWith(_projectRoot, ProjectPaths.Comparison) ||
            ProjectPaths.TryRelative(_projectRoot, directory) is null || RepositoryFiles.HasLinkAncestor(directory, _projectRoot, includeRoot: false))
        {
            return _projectRoot;
        }

        while (directory is not null && ProjectPaths.TryRelative(_projectRoot, directory) is { Length: > 0 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (definition.IsRootMarker(entry)) return directory;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // A vanished or unreadable directory doesn't rule out a marker farther up.
            }

            directory = Path.GetDirectoryName(directory);
        }

        return _projectRoot;
    }

    // Test warmup only. RunAsync holds its lease through the entire request, not just startup.
    internal async Task<LspServer> GetServerAsync(LspServerDefinition definition, string filePath, CancellationToken cancellationToken)
    {
        using var lease = Acquire(definition, filePath, cancellationToken);
        return await lease.Start.WaitAsync(cancellationToken);
    }

    private Lease Acquire(LspServerDefinition definition, string filePath, CancellationToken cancellationToken)
    {
        var root = WorkspaceRoot(definition, filePath, cancellationToken);
        var key = (definition.Id, ProjectPaths.IgnoreCase ? root.ToUpperInvariant() : root);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (_disposed)
            {
                throw new LspException("the session is ending");
            }

            if (!_servers.TryGetValue(key, out var entry) || IsDead(entry.Start))
            {
                entry = ReserveSlot(key, definition, root, entry);
            }

            entry.Users++;
            return new Lease(this, entry);
        }
    }

    // Called under _lock. A slot includes startup and any shutdown that must precede it.
    private ServerEntry ReserveSlot((string Id, string Root) key, LspServerDefinition definition, string root, ServerEntry? previous)
    {
        if (previous is { Users: > 0 } || _stopping.Contains(key))
        {
            throw new LspException($"the {definition.Language} language server is stopping; retry shortly");
        }

        if (previous is null && _servers.Count >= ServerLimit)
        {
            previous = _servers.Values.Where(e => e.Users == 0 && e.Start.IsCompleted)
                .MinBy(e => IsDead(e.Start) ? long.MinValue : e.LastUsed)
                ?? throw new LspException($"language server limit ({ServerLimit}) reached; all servers are busy or starting, retry later");
        }

        if (previous is not null)
        {
            _servers.Remove(previous.Key);
            _stopping.Add(previous.Key);
        }

        // Cancel only the wait for each caller. Even session shutdown must let the task retire the old process.
        var token = _lifetime.Token;
        var start = Task.Run(() => StartAsync(definition, root, previous, token));
        _ = ObserveAsync(start);
        return _servers[key] = new ServerEntry(key, start);
    }

    private static async Task ObserveAsync(Task start)
    {
        try
        {
            await start;
        }
        catch (Exception)
        {
            // Reported to the callers that waited; a later call starts the server again.
        }
    }

    private static bool IsDead(Task<LspServer> start)
    {
        return start.IsFaulted || start.IsCanceled || (start.IsCompletedSuccessfully && start.Result.HasExited);
    }

    private async Task<LspServer> StartAsync(LspServerDefinition definition, string workspaceRoot, ServerEntry? previous, CancellationToken lifetime)
    {
        if (previous is not null)
        {
            try
            {
                await ShutdownAsync(previous.Start);
            }
            finally
            {
                lock (_lock) _stopping.Remove(previous.Key);
            }
        }

        lifetime.ThrowIfCancellationRequested();
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        bound.CancelAfter(Timeout);
        try
        {
            return await LspServer.StartAsync(definition, _projectRoot, workspaceRoot, _findExecutable, _timings, bound.Token);
        }
        catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
        {
            throw new LspException($"the {definition.Language} language server did not answer within {TimeoutSeconds} s");
        }
    }

    private static async Task ShutdownAsync(Task<LspServer> start)
    {
        LspServer server;
        try
        {
            server = await start;
        }
        catch (Exception)
        {
            // A failed or abandoned start has already killed its process.
            return;
        }

        await server.ShutdownAsync(_shutdownBudget);
    }
}
