using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace CodeNinja.Cli;

/// <summary>Hook calls for the same child may run concurrently.</summary>
internal interface IClaudeRelayChild
{
    Task<string?> SessionStartAsync(JsonElement hook, CancellationToken cancellationToken);

    Task<string?> UserPromptSubmitAsync(JsonElement hook, CancellationToken cancellationToken);

    Task<string?> PreToolUseAsync(JsonElement hook, CancellationToken cancellationToken);

    Task<string?> PostToolUseAsync(JsonElement hook, CancellationToken cancellationToken);

    Task<string?> StopAsync(JsonElement hook, CancellationToken cancellationToken);

    Task<string?> StopFailureAsync(JsonElement hook, CancellationToken cancellationToken);
}

internal static class InteractiveRelayProtocol
{
    // Hook input may span multiple lines, but the relay requires the entire request on one line.
    public static byte[] Request(string token, string hookJson)
    {
        var hook = JsonElement.Parse(hookJson);

        return JsonSerializer.SerializeToUtf8Bytes(new InteractiveRelayRequestDto(token, hook), CliJsonContext.Relaxed.InteractiveRelayRequestDto);
    }

    public static byte[] Reply(string? output)
    {
        return JsonSerializer.SerializeToUtf8Bytes(new InteractiveRelayReplyDto(output), CliJsonContext.Relaxed.InteractiveRelayReplyDto);
    }

    public static string? ReadReply(ReadOnlySpan<byte> line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, CliJsonContext.Relaxed.InteractiveRelayReplyDto)?.Output;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Deny(string reason)
    {
        return JsonSerializer.Serialize(
            new ClaudeHookDenyReply(new ClaudeHookDenySpecific("PreToolUse", "deny", reason)),
            CliJsonContext.Relaxed.ClaudeHookDenyReply);
    }

    public static string AdditionalContext(string hookEvent, string context)
    {
        return JsonSerializer.Serialize(
            new ClaudeHookContextReply(new ClaudeHookContextSpecific(hookEvent, context)),
            CliJsonContext.Relaxed.ClaudeHookContextReply);
    }

    // Blocking Stop keeps the session running.
    public static string Block(string reason)
    {
        return JsonSerializer.Serialize(new ClaudeHookBlockReply("block", reason), CliJsonContext.Relaxed.ClaudeHookBlockReply);
    }

    public static string? EventName(JsonElement hook)
    {
        return StringProperty(hook, "hook_event_name");
    }

    public static string? StringProperty(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}

internal sealed class InteractiveRelayServer : IAsyncDisposable
{
    public const string SocketName = "r.sock";

    // PostToolUse carries the tool's whole response.
    public const int MaxRequestBytes = 32 * 1024 * 1024;

    private readonly Task _accepting;
    private readonly ConcurrentDictionary<string, Func<JsonElement, CancellationToken, Task<string?>>> _children = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _connections = new();
    private readonly Socket _listener;
    private readonly CancellationTokenSource _stop = new();
    private int _disposed;

    private InteractiveRelayServer(Socket listener, string socketPath)
    {
        _listener = listener;
        SocketPath = socketPath;
        using (ExecutionContext.SuppressFlow())
        {
            _accepting = Task.Run(AcceptAsync);
        }
    }

    public string SocketPath { get; }

    /// <summary>Use an owner-only folder to restrict access to the relay socket.</summary>
    public static InteractiveRelayServer Start(string folder)
    {
        var path = Path.Combine(folder, SocketName);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(64);

            return new InteractiveRelayServer(listener, path);
        }
        catch
        {
            listener.Dispose();

            throw;
        }
    }

    public string Register(IClaudeRelayChild child)
    {
        ArgumentNullException.ThrowIfNull(child);

        return RegisterHandler((hook, token) => AnswerClaudeAsync(child, hook, token));
    }

    public string RegisterHandler(Func<JsonElement, CancellationToken, Task<string?>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var token = RandomNumberGenerator.GetHexString(32, lowercase: true);
        _children[token] = handler;

        return token;
    }

    public void Unregister(string token)
    {
        _children.TryRemove(token, out _);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stop.CancelAsync();
        _listener.Dispose();
        await _accepting;
        await Task.WhenAll(_connections.Keys);
        _stop.Dispose();
        try
        {
            File.Delete(SocketPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal async Task<string?> AnswerAsync(ReadOnlyMemory<byte> line, CancellationToken cancellationToken)
    {
        JsonElement hook;
        Func<JsonElement, CancellationToken, Task<string?>>? child;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (InteractiveRelayProtocol.StringProperty(root, "token") is not { } token || !_children.TryGetValue(token, out child) ||
                !root.TryGetProperty("hook", out var value) || value.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            hook = value.Clone();
        }
        catch (JsonException)
        {
            return null;
        }

        return await child(hook, cancellationToken);
    }

    private static async Task<string?> AnswerClaudeAsync(IClaudeRelayChild child, JsonElement hook, CancellationToken cancellationToken)
    {
        return InteractiveRelayProtocol.EventName(hook) switch
        {
            "SessionStart" => await child.SessionStartAsync(hook, cancellationToken),
            "UserPromptSubmit" => await child.UserPromptSubmitAsync(hook, cancellationToken),
            "PreToolUse" => await child.PreToolUseAsync(hook, cancellationToken),
            "PostToolUse" => await child.PostToolUseAsync(hook, cancellationToken),
            "Stop" => await child.StopAsync(hook, cancellationToken),
            "StopFailure" => await child.StopFailureAsync(hook, cancellationToken),
            _ => null
        };
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket connection;
            try
            {
                connection = await _listener.AcceptAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = TrackAsync(connection);
        }
    }

    // Disposal must wait for requests still in flight.
    private async Task TrackAsync(Socket connection)
    {
        var serving = ServeAsync(connection);
        _connections[serving] = 0;
        try
        {
            await serving;
        }
        finally
        {
            _connections.TryRemove(serving, out _);
        }
    }

    private async Task ServeAsync(Socket connection)
    {
        await Task.Yield();
        try
        {
            await using var stream = new NetworkStream(connection, ownsSocket: true);
            if (await ReadLineAsync(stream, MaxRequestBytes, _stop.Token) is not { } line)
            {
                return;
            }

            string? output;
            try
            {
                output = await AnswerAsync(line, _stop.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The child reports its own failures. Let the hook apply its missing-reply policy.
                output = null;
            }

            await stream.WriteAsync(InteractiveRelayProtocol.Reply(output), _stop.Token);
            await stream.WriteAsync("\n"u8.ToArray(), _stop.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    // Each direction carries one line per connection, so bytes read past the newline can be discarded.
    internal static async Task<byte[]?> ReadLineAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        using var line = new MemoryStream();
        var buffer = new byte[65_536];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return line.Length == 0 ? null : line.ToArray();
            }

            var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            line.Write(buffer, 0, newline >= 0 ? newline : read);
            if (line.Length > maxBytes)
            {
                return null;
            }

            if (newline >= 0)
            {
                return line.ToArray();
            }
        }
    }
}
