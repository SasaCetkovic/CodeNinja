using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CodeNinja.Providers.ChatGpt;

/// <summary>Every callback port is taken by another process.</summary>
public sealed class CallbackPortsBusyException(IReadOnlyList<int> ports, Exception? inner = null)
    : Exception($"ports {string.Join(" and ", ports)} on 127.0.0.1 are in use", inner)
{
    public IReadOnlyList<int> Ports { get; } = ports;
}

/// <summary>
/// What the browser sent to <c>/auth/callback</c> with the right state: an authorization code, or the issuer's
/// <c>error</c> and <c>error_description</c>. <see cref="ToString"/> never shows the code.
/// </summary>
public sealed record OAuthCallbackResult(string? Code, string? Error, string? ErrorDescription)
{
    public override string ToString() => $"OAuthCallbackResult {{ Error = {Error}, ErrorDescription = {ErrorDescription} }}";
}

/// <summary>
/// A minimal HTTP/1.1 listener for the browser sign-in's redirect, bound to 127.0.0.1 only, on the first free port of a
/// list. <c>GET /auth/callback</c> with a wrong <c>state</c> gets 400 <c>State mismatch</c> and the listener keeps
/// waiting; with the right state, an <c>error</c> parameter or a code ends the wait, and a code is answered with a small
/// page that claims no outcome (the token exchange has not run yet) and says the tab can be closed. Every other path gets 404. It never contacts another process that holds a port.
/// </summary>
public sealed class OAuthCallbackListener : IAsyncDisposable
{
    public const string CallbackPath = "/auth/callback";

    private const int MaxRequestBytes = 16 * 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    private const string SuccessPage =
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>CodeNinja</title></head>" +
        "<body style=\"font-family: sans-serif; margin: 3em;\"><h1>CodeNinja received your sign-in</h1>" +
        "<p>Return to the terminal to see whether signing in finished. You can close this tab.</p></body></html>";

    private const string ErrorPage =
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>CodeNinja</title></head>" +
        "<body style=\"font-family: sans-serif; margin: 3em;\"><h1>Sign-in was not completed</h1>" +
        "<p>You can close this tab; the terminal says what happened.</p></body></html>";

    private readonly TcpListener _listener;
    private readonly string _state;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<OAuthCallbackResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _acceptLoop;

    private OAuthCallbackListener(TcpListener listener, int port, string state)
    {
        _listener = listener;
        Port = port;
        _state = state;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>The port the listener is bound to.</summary>
    public int Port { get; }

    /// <summary>
    /// Binds 127.0.0.1 on the first free port of <paramref name="ports"/> and starts answering requests.
    /// </summary>
    /// <exception cref="CallbackPortsBusyException">None of the ports is free.</exception>
    public static OAuthCallbackListener Start(IReadOnlyList<int> ports, string state)
    {
        ArgumentNullException.ThrowIfNull(ports);
        ArgumentException.ThrowIfNullOrEmpty(state);
        if (ports.Count == 0) throw new ArgumentException("at least one port is needed", nameof(ports));

        SocketException? last = null;
        foreach (int port in ports)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Start();
                return new OAuthCallbackListener(listener, port, state);
            }
            catch (SocketException ex)
            {
                listener.Dispose();
                last = ex;
            }
        }

        throw new CallbackPortsBusyException(ports, last);
    }

    /// <summary>Waits for the callback that ends the sign-in: a code or an error, both with the right state.</summary>
    public Task<OAuthCallbackResult> WaitAsync(CancellationToken cancellationToken) => _result.Task.WaitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The loop ends with the listener; nothing it was doing matters any more.
        }

        _listener.Dispose();
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        var handlers = new List<Task>();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    break;
                }

                handlers.RemoveAll(t => t.IsCompleted);
                handlers.Add(HandleAsync(client));
            }
        }
        finally
        {
            try
            {
                await Task.WhenAll(handlers).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Each handler already answered or dropped its own connection.
            }
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        // Reading stops with the listener; an answer, once due, is written even while the listener shuts down, so the
        // browser still gets its page after the sign-in has moved on.
        using (client)
        using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        using (var writeTimeout = new CancellationTokenSource(ReadTimeout))
        {
            readTimeout.CancelAfter(ReadTimeout);
            try
            {
                var stream = client.GetStream();
                string? target = await ReadRequestTargetAsync(stream, readTimeout.Token).ConfigureAwait(false);
                if (target is null)
                {
                    await WriteAsync(stream, 400, "Bad Request", "text/plain", "Bad request", writeTimeout.Token).ConfigureAwait(false);
                    return;
                }

                int queryStart = target.IndexOf('?');
                string path = queryStart < 0 ? target : target[..queryStart];
                if (!string.Equals(path, CallbackPath, StringComparison.Ordinal))
                {
                    await WriteAsync(stream, 404, "Not Found", "text/plain", "Not found", writeTimeout.Token).ConfigureAwait(false);
                    return;
                }

                var query = ParseQuery(queryStart < 0 ? string.Empty : target[(queryStart + 1)..]);
                if (!query.TryGetValue("state", out string? state) || !string.Equals(state, _state, StringComparison.Ordinal))
                {
                    await WriteAsync(stream, 400, "Bad Request", "text/plain", "State mismatch", writeTimeout.Token).ConfigureAwait(false);
                    return;
                }

                if (query.TryGetValue("error", out string? error) && !string.IsNullOrEmpty(error))
                {
                    _result.TrySetResult(new OAuthCallbackResult(null, error, query.GetValueOrDefault("error_description")));
                    await WriteAsync(stream, 400, "Bad Request", "text/html; charset=utf-8", ErrorPage, writeTimeout.Token)
                        .ConfigureAwait(false);
                    return;
                }

                if (!query.TryGetValue("code", out string? code) || string.IsNullOrEmpty(code))
                {
                    await WriteAsync(stream, 400, "Bad Request", "text/plain", "Missing authorization code", writeTimeout.Token)
                        .ConfigureAwait(false);
                    return;
                }

                _result.TrySetResult(new OAuthCallbackResult(code, null, null));
                await WriteAsync(stream, 200, "OK", "text/html; charset=utf-8", SuccessPage, writeTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException
                                           or ObjectDisposedException)
            {
                // A connection that sends nothing (a browser's speculative one) or breaks is dropped.
            }
        }
    }

    /// <summary>The request target of a <c>GET</c> request line, or null for anything else.</summary>
    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestBytes];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
            if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0) break;
        }

        string head = Encoding.ASCII.GetString(buffer, 0, length);
        int lineEnd = head.IndexOf("\r\n", StringComparison.Ordinal);
        if (lineEnd <= 0) return null;
        string[] parts = head[..lineEnd].Split(' ');
        if (parts.Length != 3 || parts[0] != "GET" || !parts[2].StartsWith("HTTP/", StringComparison.Ordinal)) return null;
        return parts[1].StartsWith('/') ? parts[1] : null;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            string name = Decode(equals < 0 ? pair : pair[..equals]);
            string value = equals < 0 ? string.Empty : Decode(pair[(equals + 1)..]);
            values.TryAdd(name, value);
        }

        return values;
    }

    private static string Decode(string text)
    {
        try
        {
            return Uri.UnescapeDataString(text.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return text;
        }
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string reason, string contentType, string body,
        CancellationToken cancellationToken)
    {
        byte[] content = Encoding.UTF8.GetBytes(body);
        string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {content.Length}\r\n" +
                      "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
