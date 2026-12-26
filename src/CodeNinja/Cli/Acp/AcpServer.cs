using System.Text.Json;
using CodeNinja.Session;

namespace CodeNinja.Cli;

internal sealed class AcpServer(AcpConnection connection, string project,
    Func<string?, AcpTerminal, CancellationToken, Task<Repl>> open, CancellationToken lifetime) : IAsyncDisposable
{
    private const int SessionLimit = 16;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Slot> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loading = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _workers = new(StringComparer.Ordinal);
    private int _opening;
    private bool _initialized;
    private bool _closing;

    private sealed class Slot(Repl repl)
    {
        internal Repl Repl { get; } = repl;
        internal CancellationTokenSource? Turn { get; set; }
    }

    internal void Receive(ReadOnlyMemory<byte> frame)
    {
        JsonElement? id = null;
        bool notification = false;
        try
        {
            using var document = AcpConnection.Parse(frame);
            var request = document.RootElement;
            if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("jsonrpc", out var rpc) ||
                rpc.ValueKind != JsonValueKind.String || !rpc.ValueEquals("2.0") ||
                !request.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String ||
                request.EnumerateObject().Any(p => p.Name is not ("jsonrpc" or "method" or "id" or "params")))
            {
                throw new AcpFault(-32600, "Invalid request.");
            }
            if (request.TryGetProperty("id", out var value))
            {
                if (value.ValueKind == JsonValueKind.String ? value.GetString()!.Any(char.IsControl) :
                    value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out _))
                {
                    throw new AcpFault(-32600, "Expected a string or integer request ID.");
                }
                id = value.Clone(); // The input buffer is reused as soon as Receive returns.
            }
            request.TryGetProperty("params", out var parameters);
            notification = id == null;
            lock (_lock)
            {
                if (_closing || lifetime.IsCancellationRequested) return;
                if (id is null)
                {
                    if (_initialized && method.ValueEquals("session/cancel") &&
                        _sessions.TryGetValue(AcpProtocol.Cancel(parameters), out var session))
                    {
                        // Synchronously marks this turn canceled without invoking callbacks under _lock.
                        _ = session.Turn?.CancelAsync();
                    }
                    return;
                }
                var key = value.ValueKind == JsonValueKind.String ? "s:" + value.GetString() : "n:" + value.GetInt64();
                if (_workers.ContainsKey(key))
                {
                    id = null;
                    throw new AcpFault(-32600, "Request ID already in use.");
                }
                Dispatch(key, id.Value, method.GetString()!, parameters);
            }
        }
        catch (Exception ex) when (ex is AcpFault or JsonException or InvalidOperationException or ArgumentException)
        {
            if (!notification)
            {
                var error = ex is AcpFault fault ? fault.Error : new AcpError(-32700, "Parse error.");
                connection.Reply(new(id, Error: error));
            }
        }
    }

    // Reserve synchronously in wire order. Slow startup, replay and turns run outside the
    // lock so a second session can progress and cancellation never waits behind a turn.
    private void Dispatch(string key, JsonElement id, string method, JsonElement parameters)
    {
        if (method == "initialize")
        {
            if (_initialized) throw new AcpFault(-32600, "Already initialized.");
            var result = AcpProtocol.Initialize(parameters);
            _initialized = true;
            connection.Reply(new(id, result));
            return;
        }
        if (!_initialized) throw new AcpFault(-32003, "Call initialize first.");

        switch (method)
        {
            case "session/new":
            case "session/load":
                var (cwd, loadId) = AcpProtocol.Open(parameters, method == "session/load");
                if (_sessions.Count + _opening >= SessionLimit) throw new AcpFault(-32004, "Session limit reached. Restart ACP.");
                if (loadId != null && (_sessions.ContainsKey(loadId) || !_loading.Add(loadId))) throw AcpFault.Busy();
                _opening++;
                _workers.Add(key, OpenAsync(key, id, cwd, loadId));
                break;
            case "session/prompt":
                var (sessionId, text) = AcpProtocol.Prompt(parameters);
                if (!_sessions.TryGetValue(sessionId, out var slot)) throw AcpFault.Unknown();
                if (slot.Turn != null) throw AcpFault.Busy();
                slot.Turn = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                _workers.Add(key, PromptAsync(key, id, slot, text, slot.Turn));
                break;
            case "session/cancel":
                throw new AcpFault(-32600, "session/cancel is a notification; omit id.");
            default:
                throw new AcpFault(-32601, "Method not supported.");
        }
    }

    private void CheckWorkspace(string cwd)
    {
        if (!Directory.Exists(cwd) || ProjectTrust.Canonical(cwd) != project || ProjectTrust.Canonical(project) != project)
        {
            throw AcpFault.Parameters("Workspace must match the operator's project root. Restart ACP in that project.");
        }
    }

    private async Task OpenAsync(string key, JsonElement id, string cwd, string? loadId)
    {
        await Task.Yield();
        Repl? repl = null;
        AcpResponse response;
        try
        {
            lifetime.ThrowIfCancellationRequested();
            CheckWorkspace(cwd);
            var terminal = new AcpTerminal(connection.Update);
            repl = await open(loadId, terminal, lifetime);
            response = new(id, loadId == null ? new AcpResult(SessionId: repl.AcpSessionId) : new AcpResult());
        }
        catch (Exception ex)
        {
            response = new(id, Error: OpenError(ex));
        }
        lock (_lock)
        {
            _opening--;
            if (loadId != null) _loading.Remove(loadId);
            if (repl != null) _sessions.Add(repl.AcpSessionId, new Slot(repl));
            _workers.Remove(key);
            connection.Reply(response);
        }
    }

    private static AcpError OpenError(Exception ex) => ex switch
    {
        AcpFault fault => fault.Error,
        SessionInUseException => AcpFault.Busy().Error,
        FileNotFoundException or DirectoryNotFoundException => AcpFault.Unknown().Error,
        SessionCorruptException or InvalidDataException => new(-32005, "Damaged or mismatched session. Verify the workspace and preview codeninja session recover in a terminal."),
        UnsetEnvironmentVariableException or ChatGptSignInException => AcpFault.Credentials().Error,
        SettingsValidationException or KeyNotFoundException or PromptException => AcpFault.Configuration().Error,
        _ => new(-32603, "Cannot open session. Check workspace, private storage, settings, credentials and prerequisites.")
    };

    private async Task PromptAsync(string key, JsonElement id, Slot slot, string prompt, CancellationTokenSource turn)
    {
        await Task.Yield();
        AcpResponse response;
        try
        {
            turn.Token.ThrowIfCancellationRequested();
            CheckWorkspace(project);
            var stop = await slot.Repl.RunAcpPromptAsync(prompt, turn.Token);
            response = new(id, new AcpResult(StopReason: stop));
        }
        catch (Exception ex)
        {
            response = new(id, Error: ex is AcpFault fault ? fault.Error : new(-32603, "Turn failed. Check provider credentials, settings and session storage."));
        }
        lock (_lock)
        {
            if (turn.IsCancellationRequested) response = new(id, new AcpResult(StopReason: "cancelled"));
            slot.Turn = null;
            _workers.Remove(key);
            connection.Reply(response);
        }
        turn.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Task[] workers;
        lock (_lock)
        {
            _closing = true;
            workers = [.. _workers.Values];
        }
        // The connection has already canceled lifetime. A start may still be adopting its lock.
        try { await Task.WhenAll(workers); }
        finally { await Task.WhenAll(_sessions.Values.Select(slot => slot.Repl.DisposeAsync().AsTask())); }
    }
}
