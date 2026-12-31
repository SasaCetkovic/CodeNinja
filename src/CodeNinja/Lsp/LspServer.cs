using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Search;

namespace CodeNinja.Lsp;

public sealed record LspTimings(TimeSpan QuietPeriod, TimeSpan FirstRequestDelay)
{
    public static LspTimings Default { get; } = new(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));
}

public sealed class LspServer : IAsyncDisposable
{
    private const int _StderrTailLines = 20;
    private const int _Created = 1;
    private const int _Changed = 2;
    private const int _Deleted = 3;

    private static readonly TimeSpan _retryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan _stderrGrace = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _exitWait = TimeSpan.FromMilliseconds(500);

    private readonly JsonRpcConnection _connection;
    private readonly Dictionary<string, OpenDocument> _open = new(ProjectPaths.Comparer);
    private readonly Process _process;

    private readonly Dictionary<string, Progress> _progress = new(StringComparer.Ordinal);
    private readonly Lock _progressLock = new();
    private readonly string _projectRoot;
    private readonly string _workspaceRoot;
    private readonly string? _serverTempDir;
    private readonly Queue<string> _stderrTail = new();
    private readonly Task _stderrPump;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly LspTimings _timings;
    private JsonElement _capabilities;
    private int _disposed;
    private long _initializedAt;
    private long _lastProgressAt;
    private string? _lastTitle;
    private long _progressOrder;
    private TaskCompletionSource _progressChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Dictionary<string, FileStamp> _snapshot;

    private LspServer(
        LspServerDefinition definition,
        string projectRoot,
        string workspaceRoot,
        string? serverTempDir,
        Process process,
        LspTimings timings,
        Dictionary<string, FileStamp> snapshot)
    {
        Definition = definition;
        _projectRoot = projectRoot;
        _workspaceRoot = workspaceRoot;
        _serverTempDir = serverTempDir;
        _process = process;
        _timings = timings;
        _snapshot = snapshot;
        _process.Exited += (_, _) => SignalProgress();
        _stderrPump = PumpStderrAsync(process.StandardError, _stop.Token);
        _connection = new JsonRpcConnection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, AnswerRequest, OnNotification);
        _connection.Start();
    }

    public LspServerDefinition Definition { get; }

    // Lifecycle tests need the PID to check that the process is gone.
    public int ProcessId => _process.Id;

    public bool HasExited
    {
        get
        {
            if (_connection.IsClosed || Volatile.Read(ref _disposed) != 0)
            {
                return true;
            }

            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    public string? LoadingTitle
    {
        get
        {
            lock (_progressLock)
            {
                return _progress.Count > 0 ? _progress.Values.MaxBy(p => p.Order).Title : _lastTitle;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        KillTree();

        // The kill is a signal: wait briefly so the process is gone, not just signaled, when this returns.
        try
        {
            using var exit = new CancellationTokenSource(_exitWait);
            await _process.WaitForExitAsync(exit.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
            // A stalled or unstarted process must not block connection cleanup.
        }

        await _connection.DisposeAsync();
        try
        {
            await _stderrPump.WaitAsync(_stderrGrace);
        }
        catch (TimeoutException)
        {
            // A grandchild may hold stderr open; the tail is not needed any more.
        }

        await _stop.CancelAsync();
        _process.Dispose();
        if (_serverTempDir is not null) PrivateRuntimeFolder.TryDelete(_serverTempDir);
        SignalProgress();
    }

    public static async Task<LspServer> StartAsync(
        LspServerDefinition definition,
        string projectRoot,
        string workspaceRoot,
        Func<string, string?> findExecutable,
        LspTimings timings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(findExecutable);
        ArgumentNullException.ThrowIfNull(timings);

        // A nested workspace must not change which executable a relative command selects.
        var (fileName, arguments) = ResolveLaunch(definition, projectRoot, findExecutable);

        // Taken before the process starts, so an edit made while it loads is reported by the first sync.
        var snapshot = await SnapshotAsync(definition, projectRoot, workspaceRoot, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workspaceRoot,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = ProcessRunner.Utf8NoBom,
            StandardErrorEncoding = ProcessRunner.Utf8NoBom
        };
        string? serverTempDir = null;
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            // Some servers lock their workspace data (e.g. JDTLS). Only expand this exact argument, not environment variables.
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument == "${serverTempDir}"
                    ? serverTempDir ??= Directory.CreateTempSubdirectory("cn-lsp-").FullName
                    : argument);
            }

            cancellationToken.ThrowIfCancellationRequested();
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException)
        {
            process.Dispose();
            if (serverTempDir is not null) PrivateRuntimeFolder.TryDelete(serverTempDir);
            if (ex is OperationCanceledException) throw;

            throw new LspException($"the {definition.Language} language server ({definition.Command}) could not start: {DisplayText.OneLine(ex.Message)}");
        }

        var server = new LspServer(definition, projectRoot, workspaceRoot, serverTempDir, process, timings, snapshot);
        try
        {
            await server.InitializeAsync(cancellationToken);

            return server;
        }
        catch
        {
            await server.DisposeAsync();

            throw;
        }
    }

    public bool Supports(string capability)
    {
        return _capabilities.ValueKind == JsonValueKind.Object &&
               _capabilities.TryGetProperty(capability, out var value) &&
               value.ValueKind is not (JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined);
    }

    public async Task SyncAsync(string targetPath, CancellationToken cancellationToken)
    {
        await _syncLock.WaitAsync(cancellationToken);
        try
        {
            var current = await SnapshotAsync(Definition, _projectRoot, _workspaceRoot, cancellationToken);
            // Sync may close documents. Only paths still open afterwards suppress watched-file events.
            foreach (var path in _open.Keys.Order(StringComparer.Ordinal).ToArray())
            {
                await SyncOpenDocumentAsync(path, ProjectPaths.Comparer.Equals(path, targetPath), cancellationToken);
            }

            var changes = new List<LspFileEvent>();
            foreach (var (path, stamp) in current.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                if (_open.ContainsKey(path))
                {
                    continue;
                }

                if (!_snapshot.TryGetValue(path, out var previous))
                {
                    changes.Add(new LspFileEvent(LspUri.FromPath(path), _Created));
                }
                else if (previous != stamp)
                {
                    changes.Add(new LspFileEvent(LspUri.FromPath(path), _Changed));
                }
            }

            foreach (var path in _snapshot.Keys.Order(StringComparer.Ordinal))
            {
                if (!_open.ContainsKey(path) && !current.ContainsKey(path))
                {
                    changes.Add(new LspFileEvent(LspUri.FromPath(path), _Deleted));
                }
            }

            if (changes.Count > 0)
            {
                await NotifyAsync("workspace/didChangeWatchedFiles", new LspDidChangeWatchedFilesParams(changes),
                    LspJsonContext.Default.LspDidChangeWatchedFilesParams, cancellationToken);
            }

            _snapshot = current;

            if (!_open.ContainsKey(targetPath))
            {
                await OpenAsync(targetPath, cancellationToken);
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    // A server can still be loading the project after the initialized notification.
    public async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (HasExited)
            {
                throw new LspException(await ExitedMessageAsync());
            }

            var next = NextWait();
            if (next.Delay is { } delay)
            {
                if (delay <= TimeSpan.Zero)
                {
                    return;
                }

                await Task.WhenAny(next.Changed, _connection.Completion, Task.Delay(delay, cancellationToken));
            }
            else
            {
                await Task.WhenAny(next.Changed, _connection.Completion).WaitAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private ReadinessWait NextWait()
    {
        lock (_progressLock)
        {
            var changed = _progressChanged.Task;
            var now = Stopwatch.GetTimestamp();
            if (_progress.Count > 0)
            {
                return new ReadinessWait(changed, null);
            }

            var quiet = _lastProgressAt == 0 ? TimeSpan.Zero : _timings.QuietPeriod - Stopwatch.GetElapsedTime(_lastProgressAt, now);
            var first = _timings.FirstRequestDelay - Stopwatch.GetElapsedTime(_initializedAt, now);

            return new ReadinessWait(changed, quiet > first ? quiet : first);
        }
    }

    public Task<JsonElement> RequestAsync<TParams>(string method, TParams parameters, JsonTypeInfo<TParams> typeInfo, CancellationToken cancellationToken)
    {
        return RequestAsync(method, JsonSerializer.SerializeToElement(parameters, typeInfo), cancellationToken);
    }

    public async Task<JsonElement> RequestAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return await _connection.RequestAsync(method, parameters, cancellationToken);
            }
            catch (JsonRpcException ex) when (ex.Code is JsonRpcException.ContentModified or JsonRpcException.ServerCancelled)
            {
                await Task.Delay(_retryDelay, cancellationToken);
                await WaitUntilReadyAsync(cancellationToken);
            }
            catch (JsonRpcException ex)
            {
                throw new LspException($"the {Definition.Language} language server ({Definition.Command}) failed {method}: {DisplayText.OneLine(ex.Message)}");
            }
            catch (JsonRpcClosedException)
            {
                throw new LspException(await ExitedMessageAsync());
            }
        }
    }

    public async Task ShutdownAsync(TimeSpan budget)
    {
        using var bound = new CancellationTokenSource(budget);
        try
        {
            if (!HasExited)
            {
                await _connection.RequestAsync("shutdown", null, bound.Token);
                await _connection.NotifyAsync("exit", null, bound.Token);
                await _process.WaitForExitAsync(bound.Token);
            }
        }
        catch (Exception)
        {
            // A server that does not stop in time, or answers shutdown with an error, is killed below.
        }

        await DisposeAsync();
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        JsonElement result;
        try
        {
            var initParams = JsonSerializer.SerializeToElement(InitializeParams(), LspJsonContext.Default.LspInitializeParams);
            result = await _connection.RequestAsync("initialize", initParams, cancellationToken);
        }
        catch (JsonRpcException ex)
        {
            throw new LspException($"the {Definition.Language} language server ({Definition.Command}) failed to start: {DisplayText.OneLine(ex.Message)}");
        }
        catch (JsonRpcClosedException)
        {
            throw new LspException(await ExitedMessageAsync());
        }

        _capabilities = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("capabilities", out var capabilities)
            ? capabilities.Clone()
            : default;
        await NotifyAsync("initialized", new LspEmptyObject(), LspJsonContext.Default.LspEmptyObject, cancellationToken);
        _initializedAt = Stopwatch.GetTimestamp();
    }

    private LspWorkspaceFolder WorkspaceFolder() => new(LspUri.FromPath(_workspaceRoot), Path.GetFileName(Path.TrimEndingDirectorySeparator(_workspaceRoot)));

    private LspInitializeParams InitializeParams()
    {
        var folder = WorkspaceFolder();
        return new LspInitializeParams(
            Environment.ProcessId,
            new LspClientInfo("CodeNinja"),
            folder.Uri,
            _workspaceRoot,
            [folder],
            new LspClientCapabilities(
                new LspGeneralCapabilities(["utf-16"]),
                new LspWindowCapabilities(WorkDoneProgress: true),
                new LspWorkspaceCapabilities(
                    Configuration: true,
                    WorkspaceFolders: true,
                    new LspDidChangeWatchedFilesCapabilities(DynamicRegistration: true, RelativePatternSupport: true),
                    new LspEmptyObject(),
                    ApplyEdit: false),
                new LspTextDocumentCapabilities(
                    new LspSynchronizationCapabilities(DidSave: false, WillSave: false),
                    new LspLinkCapabilities(LinkSupport: true),
                    new LspLinkCapabilities(LinkSupport: true),
                    new LspEmptyObject(),
                    new LspHoverCapabilities(["markdown", "plaintext"]),
                    new LspDocumentSymbolCapabilities(HierarchicalDocumentSymbolSupport: true),
                    new LspEmptyObject())));
    }

    private JsonRpcReply AnswerRequest(string method, JsonElement parameters)
    {
        switch (method)
        {
            case "window/workDoneProgress/create" or "client/registerCapability" or "client/unregisterCapability" or "window/showMessageRequest":
                return new JsonRpcReply(null);
            case "workspace/workspaceFolders":
                return new JsonRpcReply(JsonSerializer.SerializeToElement([WorkspaceFolder()], LspJsonContext.Default.LspWorkspaceFolderArray));
            case "workspace/configuration":
                var items = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("items", out var list) &&
                            list.ValueKind == JsonValueKind.Array
                    ? list.GetArrayLength()
                    : 0;

                return new JsonRpcReply(JsonSerializer.SerializeToElement(
                    Enumerable.Repeat(JsonValues.Null, items).ToArray(),
                    LspJsonContext.Default.JsonElementArray));
            case "workspace/applyEdit":
                // The LSP tool is read-only, even for server-initiated requests.
                return new JsonRpcReply(JsonSerializer.SerializeToElement(
                    new LspApplyEditReply(Applied: false),
                    LspJsonContext.Default.LspApplyEditReply));
            default:
                return JsonRpcReply.Error(JsonRpcException.MethodNotFound, $"method not found: {method}");
        }
    }

    private void OnNotification(string method, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object) return;

        // Eclipse JDTLS reports project import on language/status rather than standard work-done progress.
        if (method == "language/status" && Definition.LanguageIds.Values.Contains("java") &&
            parameters.TryGetProperty("type", out var status) && status.ValueKind == JsonValueKind.String)
        {
            switch (status.GetString())
            {
                case "Starting":
                    SetProgress(method, "Importing Java projects");
                    break;
                case "Started" or "ServiceReady" or "Error":
                    SetProgress(method, null);
                    break;
            }
            return;
        }

        if (method != "$/progress" || !parameters.TryGetProperty("token", out var token) ||
            !parameters.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String)
        {
            return;
        }

        switch (kind.GetString())
        {
            case "begin":
                SetProgress(token.GetRawText(), value.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "");
                break;
            case "end":
                SetProgress(token.GetRawText(), null);
                break;
        }
    }

    private void SetProgress(string key, string? title)
    {
        lock (_progressLock)
        {
            if (title is null)
            {
                _progress.Remove(key);
            }
            else
            {
                _progress[key] = new Progress(title, ++_progressOrder);
                _lastTitle = title;
            }

            _lastProgressAt = Stopwatch.GetTimestamp();
        }

        SignalProgress();
    }

    private void SignalProgress()
    {
        TaskCompletionSource changed;
        lock (_progressLock)
        {
            changed = _progressChanged;
            _progressChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        changed.TrySetResult();
    }

    private async Task SyncOpenDocumentAsync(string path, bool isTarget, CancellationToken cancellationToken)
    {
        var document = _open[path];
        var stamp = FileStamp.Of(path);
        if (stamp is null)
        {
            await NotifyAsync("textDocument/didClose", new LspDidCloseParams(new LspTextDocumentIdentifier(document.Uri)),
                LspJsonContext.Default.LspDidCloseParams, cancellationToken);
            _open.Remove(path);

            return;
        }

        // A same-size edit can preserve the timestamp. Verify the requested document's text even then.
        if (!isTarget && stamp == document.Stamp)
        {
            return;
        }

        string text;
        try
        {
            text = await ReadDocumentAsync(path, cancellationToken);
        }
        catch (LspException) when (!isTarget)
        {
            // A different document may be mid-write. Retry it on the next sync.
            return;
        }

        if (text != document.Text)
        {
            var version = document.Version + 1;
            var change = new LspDidChangeParams(
                new LspVersionedTextDocumentIdentifier(document.Uri, version),
                [new LspTextDocumentContentChange(text)]);
            await NotifyAsync("textDocument/didChange", change, LspJsonContext.Default.LspDidChangeParams, cancellationToken);
            document.Version = version;
            document.Text = text;
        }

        document.Stamp = stamp.Value;
    }

    private static async Task<string> ReadDocumentAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await File.ReadAllTextAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LspException($"cannot read {path}: {DisplayText.OneLine(ex.Message)}");
        }
    }

    private async Task OpenAsync(string path, CancellationToken cancellationToken)
    {
        var stamp = FileStamp.Of(path);
        var text = await ReadDocumentAsync(path, cancellationToken);
        var document = new OpenDocument(LspUri.FromPath(path), text, stamp ?? default);
        var open = new LspDidOpenParams(new LspTextDocumentItem(
            document.Uri,
            Definition.LanguageIdOf(path) ?? Definition.Id,
            document.Version,
            text));
        await NotifyAsync("textDocument/didOpen", open, LspJsonContext.Default.LspDidOpenParams, cancellationToken);
        _open[path] = document;
    }

    private async Task NotifyAsync<TParams>(string method, TParams parameters, JsonTypeInfo<TParams> typeInfo, CancellationToken cancellationToken)
    {
        try
        {
            await _connection.NotifyAsync(method, JsonSerializer.SerializeToElement(parameters, typeInfo), cancellationToken);
        }
        catch (JsonRpcClosedException)
        {
            throw new LspException(await ExitedMessageAsync());
        }
    }

    private static async Task<Dictionary<string, FileStamp>> SnapshotAsync(LspServerDefinition definition, string projectRoot, string workspaceRoot, CancellationToken cancellationToken)
    {
        var snapshot = new Dictionary<string, FileStamp>(ProjectPaths.Comparer);
        // Starting discovery at a nested directory would bypass parent rules that ignore the directory itself.
        var scope = ProjectPaths.Comparer.Equals(projectRoot, workspaceRoot) ? null : workspaceRoot;
        foreach (var file in await RepositoryFiles.DiscoverAsync(projectRoot, scope, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((definition.Serves(file) || definition.IsProjectFile(file)) && FileStamp.Of(file) is { } stamp)
            {
                snapshot[file] = stamp;
            }
        }

        return snapshot;
    }

    private static Launch ResolveLaunch(LspServerDefinition definition, string projectRoot, Func<string, string?> findExecutable)
    {
        var command = definition.Command;
        string? path;
        if (command.Contains('/') || command.Contains(Path.DirectorySeparatorChar) || Path.IsPathRooted(command))
        {
            path = Path.GetFullPath(command, projectRoot);
            if (!File.Exists(path))
            {
                throw new LspException($"the {definition.Language} language server command '{path}' does not exist; fix lsp.servers.{definition.Id} in settings");
            }
        }
        else
        {
            path = findExecutable(command)
                   ?? throw new LspException($"the {definition.Language} language server '{command}' was not found on PATH; install it or set lsp.servers.{definition.Id} in settings");
        }

        if (OperatingSystem.IsWindows() && Path.GetExtension(path).ToLowerInvariant() is ".cmd" or ".bat")
        {
            var shell = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comSpec ? comSpec : "cmd.exe";

            return new Launch(shell, ["/d", "/c", path, .. definition.Args]);
        }

        return new Launch(path, definition.Args);
    }

    private async Task PumpStderrAsync(StreamReader stderr, CancellationToken cancellationToken)
    {
        try
        {
            while (await stderr.ReadLineAsync(cancellationToken) is { } line)
            {
                lock (_stderrTail)
                {
                    _stderrTail.Enqueue(line);
                    if (_stderrTail.Count > _StderrTailLines)
                    {
                        _stderrTail.Dequeue();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // The process is gone, or the server was disposed; the tail holds what it wrote.
        }
    }

    // The connection can close before the final stderr lines arrive.
    private async Task<string> ExitedMessageAsync()
    {
        try
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                using var exit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                exit.CancelAfter(_exitWait);
                await _process.WaitForExitAsync(exit.Token);
            }

            await _stderrPump.WaitAsync(_stderrGrace);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            // A stalled stderr pump must not delay the exit error indefinitely.
        }

        string tail;
        lock (_stderrTail)
        {
            tail = DisplayText.OneLine(string.Join('\n', _stderrTail));
        }

        var message = $"the {Definition.Language} language server ({Definition.Command}) exited";

        return tail.Length == 0 ? message : $"{message}: {tail}";
    }

    private void KillTree()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // Already exited, or a descendant could not be killed: nothing more to do.
        }
    }

    private readonly record struct ReadinessWait(Task Changed, TimeSpan? Delay);

    private readonly record struct Progress(string Title, long Order);

    private sealed record Launch(string FileName, IReadOnlyList<string> Arguments);

    private readonly record struct FileStamp(long Length, long LastWriteTicks, string? LinkTarget)
    {
        public static FileStamp? Of(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return null;

                // Keep the opened URI, but track edits to the target and retargeting to a file with the same size and timestamp.
                string? linkTarget = null;
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 && info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
                {
                    if (!target.Exists) return null;
                    info = target;
                    linkTarget = target.FullName;
                }

                return new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks, linkTarget);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }
    }

    private sealed class OpenDocument(string uri, string text, FileStamp stamp)
    {
        public string Uri { get; } = uri;
        public string Text { get; set; } = text;
        public int Version { get; set; } = 1;
        public FileStamp Stamp { get; set; } = stamp;
    }
}
