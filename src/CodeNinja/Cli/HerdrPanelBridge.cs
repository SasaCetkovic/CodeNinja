using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Cli;

// One local, opt-in channel per REPL. Core only sees the random discovery label. The app
// owns ping and one request slot; this worker is the sole writer of snapshots and replies.
internal sealed partial class HerdrPanelBridge : IAsyncDisposable
{
    private const int _MaxRequestBytes = 32 * 1024;
    private const int _MaxSnapshotBytes = 1024 * 1024; // Herdr readTextFile limit
    private readonly ChannelFiles _files;
    private readonly Func<JsonObject> _snapshot;
    private readonly Func<JsonObject, CancellationToken, Task<string?>> _handle;
    private readonly CancellationTokenSource _stop;
    private readonly HashSet<string> _consumed = new(StringComparer.Ordinal);
    private readonly string _terminal;
    private Task _worker = Task.CompletedTask;
    private int _disposed;
    private int _refresh;

    internal void RequestRefresh() => Volatile.Write(ref _refresh, 1);
    // Only the worker writes. Readers must never pair one session's ping with another session's id.
    private sealed record Heartbeat(string? Session, long Published, long Ping, TaskCompletionSource<bool> NextConnection);
    private volatile Heartbeat _heartbeat = new(null, 0, 0, new(TaskCreationOptions.RunContinuationsAsynchronously));
    private long _sessionStarted;
    private TurnNode? _pingFile;
    private TurnNode? _pending;
    private TurnNode? _publishedFile;

    private HerdrPanelBridge(
        ChannelFiles files,
        string terminal,
        Func<JsonObject> snapshot,
        Func<JsonObject, CancellationToken, Task<string?>> handle,
        CancellationToken cancellationToken)
    {
        _files = files;
        _terminal = terminal;
        _snapshot = snapshot;
        _handle = handle;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal bool Connected => IsConnected(_heartbeat);

    // Observe the current connection and arm the next wake atomically. Even a disconnect and
    // reconnect during a slow Git probe must wake the reader, but routine pings should not.
    internal (bool Connected, Task<bool> Next) ObserveConnection()
    {
        var heartbeat = _heartbeat;
        return (IsConnected(heartbeat), heartbeat.NextConnection.Task);
    }

    private void UpdateHeartbeat(Heartbeat next)
    {
        var previous = _heartbeat;
        if (IsConnected(next) && !IsConnected(previous))
        {
            _heartbeat = next with { NextConnection = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            previous.NextConnection.TrySetResult(true);
        }
        else
        {
            _heartbeat = next;
        }
    }

    internal bool ConnectedTo(string session)
    {
        var heartbeat = _heartbeat;
        return heartbeat.Session == session && IsConnected(heartbeat);
    }

    private bool IsConnected(Heartbeat heartbeat)
    {
        var now = Now;
        return !_stop.IsCancellationRequested && now - heartbeat.Ping is >= 0 and < 10_000 && now - heartbeat.Published is >= 0 and < 12_000;
    }

    internal static async Task<HerdrPanelBridge?> StartAsync(
        string home,
        string terminal,
        string hc,
        Func<JsonObject> snapshot,
        Func<JsonObject, CancellationToken, Task<string?>> handle,
        CancellationToken cancellationToken)
    {
        HerdrPanelBridge? bridge = null;
        try
        {
            if (!Repl.ValidCoreId(terminal) || !Path.IsPathFullyQualified(hc) || cancellationToken.IsCancellationRequested) return null;
            bridge = new HerdrPanelBridge(ChannelFiles.Create(home), terminal, snapshot, handle, cancellationToken);
            bridge.Publish();
            var start = new ProcessStartInfo(hc) { CreateNoWindow = true, ArgumentList = { "label", terminal, "codeninja.bridge=" + bridge._files.Channel } };
            HcConnection.Configure(start);
            var label = await ProcessRunner.RunAsync(start, new ProcessRunOptions(HerdrProcessRunner.Timeout, MaxCapturedChars: 0), cancellationToken);
            if (!label.TimedOut && label.ExitCode == 0 && !cancellationToken.IsCancellationRequested)
            {
                using (ExecutionContext.SuppressFlow()) bridge._worker = bridge.RunAsync();
                return bridge;
            }
        }
        catch (Exception)
        {
            // An optional panel must never prevent startup or print sensitive paths or data.
        }

        if (bridge is not null)
        {
            bridge._files.Delete();
            bridge._stop.Dispose();
        }
        return null;
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        try
        {
            while (true)
            {
                await Task.Delay(200, token);
                _files.Check();
                if (_files.Inspect("snapshot.json") != _publishedFile) break;
                var ping = ReadPing();
                if (ping != _heartbeat.Ping) UpdateHeartbeat(_heartbeat with { Ping = ping });
                if (Interlocked.Exchange(ref _refresh, 0) != 0 || Now - _heartbeat.Published is < 0 or >= 3_000) Publish();
                if (TakeRequest() is { } request) await RespondAsync(request.Data, request.Id, token);
            }
        }
        catch (Exception)
        {
            // Cancellation, replaced storage or unavailable REPL state: fall back to the terminal.
        }
        finally
        {
            _heartbeat = _heartbeat with { Ping = 0 };
            _heartbeat.NextConnection.TrySetResult(false);
            // Core has no conditional label removal. Never clear a newer REPL's label on this terminal.
            _files.Delete();
        }
    }

    private void Publish()
    {
        var data = _snapshot();
        var session = Text(data, "session");
        if (string.IsNullOrEmpty(session))
        {
            // A session switch briefly has no coherent snapshot. Retry on the next poll.
            if (_heartbeat.Session is null) throw new InvalidDataException();
            _heartbeat = _heartbeat with { Published = 0 };
            return;
        }
        data["version"] = 1;
        data["channel"] = _files.Channel;
        data["terminal"] = _terminal;
        var timestamp = Now;
        if (_heartbeat.Session != session)
        {
            // A panel showing the previous session cannot take questions for the new one.
            _sessionStarted = timestamp;
            _heartbeat = _heartbeat with { Ping = 0 };
        }
        data["timestamp"] = timestamp;
        _publishedFile = _files.Publish("snapshot.json", data, _MaxSnapshotBytes);
        UpdateHeartbeat(_heartbeat with { Session = session, Published = timestamp });
    }

    private long ReadPing()
    {
        try
        {
            if (_files.Inspect("ping") is not { Regular: true, Size: > 0 and <= 20 } node) return 0;
            if (node == _pingFile) return _heartbeat.Ping;
            var bytes = _files.Read("ping", node);
            _pingFile = node;
            return long.TryParse(bytes, NumberStyles.None, CultureInfo.InvariantCulture, out var stamp) && stamp >= _sessionStarted && stamp <= Now ? stamp : 0;
        }
        catch (IOException)
        {
            // A replacement may race the read; keep the prior heartbeat only until its original expiry.
            return _heartbeat.Ping;
        }
    }

    private (JsonObject Data, string Id)? TakeRequest()
    {
        var node = _files.Inspect("request.json");
        // Herdr compare-and-create writes directly into a newly created file. Wait a poll
        // for its metadata to settle; never consume a partial write or follow a replaced path.
        if (node != _pending) { _pending = node; return null; }
        if (node is not { } entry) return null;
        _pending = null;
        var bytes = entry is { Regular: true, Size: > 0 and <= _MaxRequestBytes } ? _files.Read("request.json", entry) : null;
        _files.Consume(entry);
        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 2 };
            if (bytes is null || JsonNode.Parse(bytes, documentOptions: options) is not JsonObject request) return null;
            var id = Text(request, "id");
            return id is { Length: >= 8 and <= 64 } && id.All(char.IsAsciiLetterOrDigit) ? (request, id) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // JsonNode also decodes property names and escaped strings lazily.
            return null;
        }
    }

    private async Task RespondAsync(JsonObject request, string id, CancellationToken cancellationToken)
    {
        string? error;
        try
        {
            error = Validate(request, id);
            if (error is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                error = await _handle(request, cancellationToken);
            }
        }
        catch (Exception)
        {
            error = "Could not process this request.";
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (error is not null) error = DisplayText.Safe(error[..Math.Min(error.Length, 512)]);
        _files.Publish("response.json", new JsonObject { ["id"] = id, ["error"] = error }, 4096);
        Publish();
    }

    private string? Validate(JsonObject request, string id)
    {
        if (request["version"] is not JsonValue version || !version.TryGetValue<int>(out var v) || v != 1 || Text(request, "channel") != _files.Channel)
            return "Wrong panel version or channel.";
        var session = Text(request, "session");
        if (session != _heartbeat.Session || session != Text(_snapshot(), "session")) return "The session has changed.";
        if (!Connected) return "The panel is disconnected.";
        var validAction = Text(request, "action") switch
        {
            "chat" => request.Count == 6,
            "answer" => request.Count == 7 && !string.IsNullOrEmpty(Text(request, "question")),
            _ => false
        };
        if (!validAction || Text(request, "text") is null) return "Invalid panel action.";
        // Never evict an id and make a delayed retry actionable again. Bound memory per run.
        if (_consumed.Count >= 16_384) return "Panel request limit reached. Restart CodeNinja.";
        return _consumed.Add(id) ? null : "Duplicate panel request.";
    }

    private static string? Text(JsonObject data, string key) => data[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            await _worker;
            return;
        }
        try { await _stop.CancelAsync(); }
        catch (AggregateException) { /* Cancellation still reached the worker. */ }
        await _worker;
        _stop.Dispose();
    }
}
