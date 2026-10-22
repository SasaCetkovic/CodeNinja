using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CodeNinja.Cli;

/// <summary>
///     An interactive <c>claude</c> child as the relay serves it: one method per hook event, each given the hook's stdin
///     JSON and returning what the hook prints (null for nothing). They may be called concurrently.
/// </summary>
internal interface IClaudeRelayChild
{
    Task<string?> SessionStartAsync(JsonElement hook, CancellationToken cancellationToken);

    Task<string?> UserPromptSubmitAsync(JsonElement hook, CancellationToken cancellationToken);

    Task<string?> PreToolUseAsync(JsonElement hook, CancellationToken cancellationToken);

    Task<string?> PostToolUseAsync(JsonElement hook, CancellationToken cancellationToken);

    Task<string?> StopAsync(JsonElement hook, CancellationToken cancellationToken);

    Task<string?> StopFailureAsync(JsonElement hook, CancellationToken cancellationToken);
}

/// <summary>
///     The relay's wire format and the hook replies it carries. A request is one line, <c>{"token":…,"hook":&lt;the hook's
///     stdin JSON&gt;}</c>; a reply is one line, <c>{"output":&lt;text or null&gt;}</c>.
/// </summary>
internal static class ClaudeRelayProtocol
{
    private static readonly JsonWriterOptions _writerOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    ///     A request line, without its line break; <paramref name="hookJson" /> must be one JSON value, which may have
    ///     whitespace around it (Claude Code ends the hook's stdin with a line break) and is written on one line.
    /// </summary>
    /// <exception cref="JsonException"><paramref name="hookJson" /> is not JSON.</exception>
    public static byte[] Request(string token, string hookJson)
    {
        using var hook = JsonDocument.Parse(hookJson);

        return Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("token", token);
            w.WritePropertyName("hook");
            hook.RootElement.WriteTo(w);
            w.WriteEndObject();
        });
    }

    /// <summary>A reply line, without its line break.</summary>
    public static byte[] Reply(string? output)
    {
        return Write(w =>
        {
            w.WriteStartObject();
            if (output is null)
            {
                w.WriteNull("output");
            }
            else
            {
                w.WriteString("output", output);
            }

            w.WriteEndObject();
        });
    }

    /// <summary>A reply line's output; null when it has none or is no reply.</summary>
    public static string? ReadReply(ReadOnlySpan<byte> line)
    {
        try
        {
            using var document = JsonDocument.Parse(line.ToArray());

            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.String
                ? output.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The <c>PreToolUse</c> reply that stops the command, with <paramref name="reason" /> as its result.</summary>
    public static string Deny(string reason)
    {
        return Text(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("hookSpecificOutput");
            w.WriteString("hookEventName", "PreToolUse");
            w.WriteString("permissionDecision", "deny");
            w.WriteString("permissionDecisionReason", reason);
            w.WriteEndObject();
            w.WriteEndObject();
        });
    }

    /// <summary>The reply of <paramref name="hookEvent" /> that adds <paramref name="context" /> for the model.</summary>
    public static string AdditionalContext(string hookEvent, string context)
    {
        return Text(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("hookSpecificOutput");
            w.WriteString("hookEventName", hookEvent);
            w.WriteString("additionalContext", context);
            w.WriteEndObject();
            w.WriteEndObject();
        });
    }

    /// <summary>The <c>Stop</c> reply that makes the session go on with <paramref name="reason" />.</summary>
    public static string Block(string reason)
    {
        return Text(w =>
        {
            w.WriteStartObject();
            w.WriteString("decision", "block");
            w.WriteString("reason", reason);
            w.WriteEndObject();
        });
    }

    /// <summary>The hook's <c>hook_event_name</c>; null when it has none.</summary>
    public static string? EventName(JsonElement hook)
    {
        return StringProperty(hook, "hook_event_name");
    }

    /// <summary>The string value of <paramref name="element" />'s property <paramref name="name" />; null when it has none.</summary>
    public static string? StringProperty(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string Text(Action<Utf8JsonWriter> write)
    {
        return Encoding.UTF8.GetString(Write(write));
    }

    private static byte[] Write(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, _writerOptions))
        {
            write(writer);
        }

        return buffer.ToArray();
    }
}

/// <summary>
///     The relay the hooks of the interactive <c>claude</c> children call (<c>codeninja claude-relay hook</c>): one per REPL,
///     listening on the Unix socket <c>r.sock</c> in an owner-only folder. Each child has a random token
///     (<see cref="Register" />); a request is answered by the child its token names, per hook event, and a request with an
///     unknown token, an unknown event or no valid JSON is answered with no output. Each connection carries one request and
///     one reply. Nothing here logs: a child reports its own failures.
/// </summary>
internal sealed class ClaudeRelayServer : IAsyncDisposable
{
    /// <summary>The socket's file name in the relay's folder.</summary>
    public const string SocketName = "r.sock";

    /// <summary>The longest request line, in bytes: a <c>PostToolUse</c> carries the tool's whole response.</summary>
    public const int MaxRequestBytes = 32 * 1024 * 1024;

    private readonly Task _accepting;
    private readonly ConcurrentDictionary<string, IClaudeRelayChild> _children = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _connections = new();
    private readonly Socket _listener;
    private readonly CancellationTokenSource _stop = new();
    private int _disposed;

    private ClaudeRelayServer(Socket listener, string socketPath)
    {
        _listener = listener;
        SocketPath = socketPath;
        using (ExecutionContext.SuppressFlow())
        {
            _accepting = Task.Run(AcceptAsync);
        }
    }

    /// <summary>The socket the hooks connect to.</summary>
    public string SocketPath { get; }

    /// <summary>Listens on <c>r.sock</c> in <paramref name="folder" />.</summary>
    /// <exception cref="SocketException">The socket cannot be bound, such as in a folder this process may not write.</exception>
    public static ClaudeRelayServer Start(string folder)
    {
        var path = Path.Combine(folder, SocketName);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(64);

            return new ClaudeRelayServer(listener, path);
        }
        catch
        {
            listener.Dispose();

            throw;
        }
    }

    /// <summary>Serves <paramref name="child" /> from now on, under the random token returned.</summary>
    public string Register(IClaudeRelayChild child)
    {
        ArgumentNullException.ThrowIfNull(child);
        var token = RandomNumberGenerator.GetHexString(32, lowercase: true);
        _children[token] = child;

        return token;
    }

    /// <summary>Stops serving the child of <paramref name="token" />; its later requests get no output.</summary>
    public void Unregister(string token)
    {
        _children.TryRemove(token, out _);
    }

    /// <summary>Stops listening, cancels the requests in progress, waits for them, and deletes the socket file.</summary>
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

    /// <summary>
    ///     The output for one request line: the hook of the child its token names, by its <c>hook_event_name</c>; null for
    ///     an unknown token or event, or a line that is not a request.
    /// </summary>
    internal async Task<string?> AnswerAsync(ReadOnlyMemory<byte> line, CancellationToken cancellationToken)
    {
        JsonElement hook;
        IClaudeRelayChild? child;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (ClaudeRelayProtocol.StringProperty(root, "token") is not { } token || !_children.TryGetValue(token, out child) ||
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

        return ClaudeRelayProtocol.EventName(hook) switch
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

    /// <summary>Serves <paramref name="connection" />, listed in <see cref="_connections" /> until it is done, so disposal waits for it.</summary>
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

    /// <summary>One connection: its request line, then the reply line; a failure of either ends it with no reply.</summary>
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
                // A child that fails answers nothing, as an unreachable relay does.
                output = null;
            }

            await stream.WriteAsync(ClaudeRelayProtocol.Reply(output), _stop.Token);
            await stream.WriteAsync("\n"u8.ToArray(), _stop.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    /// <summary>
    ///     The bytes up to the first line break of <paramref name="stream" /> (or its end); null when nothing came or the line
    ///     is longer than <paramref name="maxBytes" />.
    /// </summary>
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
