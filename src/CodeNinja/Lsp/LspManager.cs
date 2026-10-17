using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Search;
using CodeNinja.Utilities;

namespace CodeNinja.Lsp;

/// <summary>
///     The session's language servers: one per server id, started on the first call that needs it (concurrent
///     callers share one start), started again by the next call after it exited, and shared by the session and its
///     sub-agents. Each call is bounded by <c>lsp.timeout</c>, which covers the server start, the readiness wait and the
///     request. <see cref="DisposeAsync" /> shuts every server down within about three seconds.
/// </summary>
public sealed class LspManager : IAsyncDisposable
{
    private static readonly TimeSpan _shutdownBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _disposeBound = TimeSpan.FromSeconds(3);

    private readonly Func<string, string?> _findExecutable;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _lock = new();
    private readonly string _projectRoot;
    private readonly Dictionary<string, Task<LspServer>> _servers = new(StringComparer.OrdinalIgnoreCase);
    private readonly LspSettings? _settings;
    private readonly LspTimings _timings;
    private bool _disposed;

    /// <param name="findExecutable">
    ///     Finds a bare server command; <see cref="ExecutableSearch.FindOnPath(string, bool)" /> with <c>PATHEXT</c> when null.
    /// </param>
    /// <param name="timings">The readiness wait's delays; <see cref="LspTimings.Default" /> when null.</param>
    public LspManager(string projectRoot, LspSettings? settings, Func<string, string?>? findExecutable = null, LspTimings? timings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        _settings = settings;
        _findExecutable = findExecutable ?? (name => ExecutableSearch.FindOnPath(name, tryPathExtensions: true));
        _timings = timings ?? LspTimings.Default;
    }

    /// <summary>The <c>lsp.timeout</c> in seconds: the setting, or its default.</summary>
    public int TimeoutSeconds => _settings?.Timeout ?? LspSettings.DefaultTimeout;

    // CancellationTokenSource timers accept at most UInt32.MaxValue - 1 milliseconds.
    private TimeSpan Timeout => TimeSpan.FromMilliseconds(Math.Min(TimeoutSeconds * 1000L, uint.MaxValue - 1L));

    /// <summary>
    ///     Shuts every server down (<c>shutdown</c>, <c>exit</c>, then a tree kill), in parallel and within about three
    ///     seconds in all; a start still running is abandoned and its process killed. Later calls fail.
    /// </summary>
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
            starts = _servers.Values.ToArray();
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

    /// <summary>The server for <paramref name="path" />, with its <c>lsp.servers</c> override; null when none serves it.</summary>
    public LspServerDefinition? ServerFor(string path)
    {
        return LspServers.FindByPath(path, _settings);
    }

    /// <summary>
    ///     Runs one operation against the server for <paramref name="filePath" />: starts it if need be, checks that it
    ///     declares <paramref name="capability" />, brings it in sync with the disk, waits until it is ready and runs
    ///     <paramref name="run" />, all within <c>lsp.timeout</c>. Every failure comes back as an <c>error:</c> line; only the
    ///     caller's cancellation is thrown, and it leaves the server running.
    /// </summary>
    /// <param name="operation">The tool operation, as a capability error names it.</param>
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
            started = await GetServerAsync(server, bound.Token);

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

    /// <summary>
    ///     The running server for <paramref name="definition" />'s id: the one already started, or a new start that
    ///     concurrent callers share. A server that exited, or a start that failed, is replaced by a new start. The start
    ///     runs under the manager's lifetime and <c>lsp.timeout</c>, not the caller's token, so a caller that stops waiting
    ///     leaves it running for the next.
    /// </summary>
    internal async Task<LspServer> GetServerAsync(LspServerDefinition definition, CancellationToken cancellationToken)
    {
        Task<LspServer> start;
        LspServer? exited = null;
        lock (_lock)
        {
            if (_disposed)
            {
                throw new LspException("the session is ending");
            }

            if (_servers.TryGetValue(definition.Id, out var existing) && !IsDead(existing))
            {
                start = existing;
            }
            else
            {
                if (existing is { IsCompletedSuccessfully: true })
                {
                    exited = existing.Result;
                }

                var token = _lifetime.Token;
                start = Task.Run(() => StartAsync(definition, token), token);

                // Observed here too: a caller that stopped waiting never sees a later failure.
                _ = ObserveAsync(start);
                _servers[definition.Id] = start;
            }
        }

        if (exited is not null)
        {
            await exited.DisposeAsync();
        }

        return await start.WaitAsync(cancellationToken);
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

    private async Task<LspServer> StartAsync(LspServerDefinition definition, CancellationToken lifetime)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        bound.CancelAfter(Timeout);
        try
        {
            return await LspServer.StartAsync(definition, _projectRoot, _findExecutable, _timings, bound.Token);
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
