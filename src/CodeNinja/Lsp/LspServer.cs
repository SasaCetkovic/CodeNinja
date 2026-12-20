using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Search;

namespace CodeNinja.Lsp;

/// <summary>
///     How long the readiness wait holds a request back: <paramref name="QuietPeriod" /> after the last work-done progress
///     begin or end, and <paramref name="FirstRequestDelay" /> after <c>initialized</c>.
/// </summary>
public sealed record LspTimings(TimeSpan QuietPeriod, TimeSpan FirstRequestDelay)
{
    public static LspTimings Default { get; } = new(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));
}

/// <summary>
///     One running language server process: launch in the project root, <c>initialize</c>/<c>initialized</c>, the
///     answers to the server's own requests, work-done progress tracking and the readiness wait, the disk sync before each
///     request (the file snapshot and the open documents), and shutdown. Its stderr is kept as a 20-line tail that only
///     error results quote. Concurrent calls are safe; the sync step runs one at a time.
/// </summary>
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

    // Work-done progress in flight: token (raw JSON) → its title and begin order.
    private readonly Dictionary<string, Progress> _progress = new(StringComparer.Ordinal);
    private readonly Lock _progressLock = new();
    private readonly string _projectRoot;
    private readonly Queue<string> _stderrTail = new();
    private readonly Task _stderrPump;
    // Canceled when the server is disposed: the stderr pump and the exit wait stop with it.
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
        Process process,
        LspTimings timings,
        Dictionary<string, FileStamp> snapshot)
    {
        Definition = definition;
        _projectRoot = projectRoot;
        _process = process;
        _timings = timings;
        _snapshot = snapshot;
        _process.Exited += (_, _) => SignalProgress();
        _stderrPump = PumpStderrAsync(process.StandardError, _stop.Token);
        _connection = new JsonRpcConnection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, AnswerRequest, OnNotification);
        _connection.Start();
    }

    public LspServerDefinition Definition { get; }

    /// <summary>The OS process id, for tests that check the process is gone.</summary>
    public int ProcessId => _process.Id;

    /// <summary>Whether the process has exited or its connection has closed; the next call then starts a new server.</summary>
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

    /// <summary>The title of the newest work-done progress still in flight, else of the last one seen; null when none was.</summary>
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

    /// <summary>
    ///     Kills the process tree without asking (a server that already exited, or one whose start failed) and releases the
    ///     connection. Never throws.
    /// </summary>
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
            // It did not exit within the wait, or never started; nothing more to do.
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
        SignalProgress();
    }

    /// <summary>
    ///     Starts the server: resolves its command, takes the first file snapshot, launches it in
    ///     <paramref name="projectRoot" /> and runs <c>initialize</c> and <c>initialized</c>. A failed start leaves no process.
    /// </summary>
    /// <exception cref="LspException">The command is not found, cannot start, or the server fails or exits during startup.</exception>
    public static async Task<LspServer> StartAsync(
        LspServerDefinition definition,
        string projectRoot,
        Func<string, string?> findExecutable,
        LspTimings timings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(findExecutable);
        ArgumentNullException.ThrowIfNull(timings);

        var (fileName, arguments) = ResolveLaunch(definition, projectRoot, findExecutable);

        // Taken before the process starts, so an edit made while it loads is reported by the first sync.
        var snapshot = await SnapshotAsync(definition, projectRoot, cancellationToken);

        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = projectRoot,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = ProcessRunner.Utf8NoBom,
            StandardErrorEncoding = ProcessRunner.Utf8NoBom
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            process.Dispose();

            throw new LspException($"the {definition.Language} language server ({definition.Command}) could not start: {DisplayText.OneLine(ex.Message)}");
        }

        var server = new LspServer(definition, projectRoot, process, timings, snapshot);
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

    /// <summary>Whether the server declared <paramref name="capability" /> (present, and neither <c>false</c> nor <c>null</c>).</summary>
    public bool Supports(string capability)
    {
        return _capabilities.ValueKind == JsonValueKind.Object &&
               _capabilities.TryGetProperty(capability, out var value) &&
               value.ValueKind is not (JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined);
    }

    /// <summary>
    ///     Brings the server in sync with the disk: an open document that changed gets <c>didChange</c> (full text) and one
    ///     that is gone gets <c>didClose</c>; every other source file created, changed or deleted since the last snapshot
    ///     goes in one <c>workspace/didChangeWatchedFiles</c>, with every project file (such as <c>go.mod</c>) that changed; and <paramref name="targetPath" /> is opened when it is not
    ///     open yet. Opened documents stay open.
    /// </summary>
    public async Task SyncAsync(string targetPath, CancellationToken cancellationToken)
    {
        await _syncLock.WaitAsync(cancellationToken);
        try
        {
            var current = await SnapshotAsync(Definition, _projectRoot, cancellationToken);
            var opened = _open.Keys.ToHashSet(ProjectPaths.Comparer);
            foreach (var path in opened.Order(StringComparer.Ordinal))
            {
                await SyncOpenDocumentAsync(path, cancellationToken);
            }

            var changes = new List<LspFileEvent>();
            foreach (var (path, stamp) in current.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                if (opened.Contains(path))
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
                if (!opened.Contains(path) && !current.ContainsKey(path))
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

    /// <summary>
    ///     Waits until no work-done progress is in flight and <see cref="LspTimings.QuietPeriod" /> has passed since the last
    ///     progress begin or end, and at least <see cref="LspTimings.FirstRequestDelay" /> since <c>initialized</c>.
    /// </summary>
    /// <exception cref="LspException">The server exited meanwhile.</exception>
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

    /// <summary>
    ///     What the readiness wait waits for next: with progress in flight, only its next change; otherwise the rest of the
    ///     quiet period or of the first-request delay, whichever is longer (ready when it is not positive).
    /// </summary>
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

    /// <summary>
    ///     Sends a request and returns its result. An answer of <c>ContentModified</c> or <c>ServerCancelled</c> is retried,
    ///     after the readiness wait, until <paramref name="cancellationToken" /> ends it.
    /// </summary>
    /// <exception cref="LspException">The server answered with another error, or exited.</exception>
    /// <summary>Sends a typed LSP request using its compile-time <see cref="JsonTypeInfo{T}" />.</summary>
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

    /// <summary>
    ///     Asks the server to stop (<c>shutdown</c>, then <c>exit</c>), waits for the process within
    ///     <paramref name="budget" />, then kills its tree. Never throws.
    /// </summary>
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

    private LspInitializeParams InitializeParams()
    {
        var root = LspUri.FromPath(_projectRoot);
        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(_projectRoot));

        return new LspInitializeParams(
            Environment.ProcessId,
            new LspClientInfo("CodeNinja"),
            root,
            _projectRoot,
            [new LspWorkspaceFolder(root, folderName)],
            new LspClientCapabilities(
                new LspGeneralCapabilities(["utf-16"]),
                new LspWindowCapabilities(WorkDoneProgress: true),
                new LspWorkspaceCapabilities(
                    Configuration: true,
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

    /// <summary>
    ///     Answers a request from the server: <c>null</c> for progress creation, capability (un)registration and message
    ///     requests, one <c>null</c> per item for <c>workspace/configuration</c>, <c>{applied: false}</c> for
    ///     <c>workspace/applyEdit</c> (the tool never edits), and method-not-found for anything else.
    /// </summary>
    private static JsonRpcReply AnswerRequest(string method, JsonElement parameters)
    {
        switch (method)
        {
            case "window/workDoneProgress/create" or "client/registerCapability" or "client/unregisterCapability" or "window/showMessageRequest":
                return new JsonRpcReply(null);
            case "workspace/configuration":
                var items = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("items", out var list) &&
                            list.ValueKind == JsonValueKind.Array
                    ? list.GetArrayLength()
                    : 0;

                return new JsonRpcReply(JsonSerializer.SerializeToElement(
                    Enumerable.Repeat(JsonValues.Null, items).ToArray(),
                    LspJsonContext.Default.JsonElementArray));
            case "workspace/applyEdit":
                return new JsonRpcReply(JsonSerializer.SerializeToElement(
                    new LspApplyEditReply(Applied: false),
                    LspJsonContext.Default.LspApplyEditReply));
            default:
                return JsonRpcReply.Error(JsonRpcException.MethodNotFound, $"method not found: {method}");
        }
    }

    private void OnNotification(string method, JsonElement parameters)
    {
        if (method != "$/progress" || parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("token", out var token) ||
            !parameters.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var key = token.GetRawText();
        lock (_progressLock)
        {
            switch (kind.GetString())
            {
                case "begin":
                    var title = value.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                    _progress[key] = new Progress(title, ++_progressOrder);
                    _lastTitle = title;

                    break;
                case "end":
                    _progress.Remove(key);

                    break;
                default:
                    return;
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

    private async Task SyncOpenDocumentAsync(string path, CancellationToken cancellationToken)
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

        if (stamp == document.Stamp)
        {
            return;
        }

        string text;
        try
        {
            text = await File.ReadAllTextAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable for now (being written, say); the next sync tries again.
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

    private async Task OpenAsync(string path, CancellationToken cancellationToken)
    {
        var stamp = FileStamp.Of(path);
        string text;
        try
        {
            text = await File.ReadAllTextAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LspException($"cannot read {path}: {DisplayText.OneLine(ex.Message)}");
        }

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

    /// <summary>
    ///     The server's source and project files that repository discovery lists (ignore files respected), with their
    ///     stamps.
    /// </summary>
    private static async Task<Dictionary<string, FileStamp>> SnapshotAsync(LspServerDefinition definition, string projectRoot, CancellationToken cancellationToken)
    {
        var snapshot = new Dictionary<string, FileStamp>(ProjectPaths.Comparer);
        foreach (var file in await RepositoryFiles.DiscoverAsync(projectRoot, null, cancellationToken))
        {
            if ((definition.Serves(file) || definition.IsProjectFile(file)) && FileStamp.Of(file) is { } stamp)
            {
                snapshot[file] = stamp;
            }
        }

        return snapshot;
    }

    /// <summary>
    ///     The executable and arguments that start <paramref name="definition" />. A command with a directory part is a path
    ///     (relative to the project root); a bare name is looked up on <c>PATH</c>. On Windows a <c>.cmd</c> or <c>.bat</c>
    ///     runs through <c>cmd.exe /d /c</c>.
    /// </summary>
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

    /// <summary>
    ///     The error for a server that exited: its stderr tail, once the process has had a moment to finish writing it.
    /// </summary>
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
            // Report what the tail holds so far.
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

    /// <summary>
    ///     The progress change the readiness wait can stop at, and how long it waits at most; no delay while work-done
    ///     progress is in flight.
    /// </summary>
    private readonly record struct ReadinessWait(Task Changed, TimeSpan? Delay);

    /// <summary>A work-done progress in flight: its title and the order it began in.</summary>
    private readonly record struct Progress(string Title, long Order);

    /// <summary>The executable and arguments that start a server.</summary>
    private sealed record Launch(string FileName, IReadOnlyList<string> Arguments);

    /// <summary>A file's size and last write time, compared to tell whether it changed between two syncs.</summary>
    private readonly record struct FileStamp(long Length, long LastWriteTicks)
    {
        public static FileStamp? Of(string path)
        {
            try
            {
                var info = new FileInfo(path);

                return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }
    }

    /// <summary>A document the server has open, with the text and version it was last sent.</summary>
    private sealed class OpenDocument(string uri, string text, FileStamp stamp)
    {
        public string Uri { get; } = uri;
        public string Text { get; set; } = text;
        public int Version { get; set; } = 1;
        public FileStamp Stamp { get; set; } = stamp;
    }
}
