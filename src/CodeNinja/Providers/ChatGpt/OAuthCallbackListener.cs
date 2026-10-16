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
///     What the browser sent to <c>/auth/callback</c> with the right state: an authorization code, or the issuer's
///     <c>error</c> and <c>error_description</c>. <see cref="ToString" /> never shows the code.
/// </summary>
public sealed record OAuthCallbackResult(string? Code, string? Error, string? ErrorDescription)
{
    public override string ToString()
    {
        return $"OAuthCallbackResult {{ Error = {Error}, ErrorDescription = {ErrorDescription} }}";
    }
}

/// <summary>
///     A minimal HTTP/1.1 listener for the browser sign-in's redirect, bound to 127.0.0.1 only, on the first free port of a
///     list. <c>GET /auth/callback</c> with a wrong <c>state</c> gets 400 <c>State mismatch</c> and the listener keeps
///     waiting; with the right state, an <c>error</c> parameter or a code ends the wait, and a code is answered with a small
///     page that claims no outcome (the token exchange has not run yet) and says the tab can be closed. Every other path gets 404. It never contacts another process that holds a port.
/// </summary>
public sealed class OAuthCallbackListener : IAsyncDisposable
{
    private const string _CallbackPath = "/auth/callback";

    private const int _MaxRequestBytes = 16 * 1024;

    private const string _HtmlContentType = "text/html; charset=utf-8";

    private const string _SuccessPage =
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>CodeNinja</title></head>" +
        "<body style=\"font-family: sans-serif; margin: 3em;\"><h1>CodeNinja received your sign-in</h1>" +
        "<p>Return to the terminal to see whether signing in finished. You can close this tab.</p></body></html>";

    private const string _ErrorPage =
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>CodeNinja</title></head>" +
        "<body style=\"font-family: sans-serif; margin: 3em;\"><h1>Sign-in was not completed</h1>" +
        "<p>You can close this tab; the terminal says what happened.</p></body></html>";

    private static readonly TimeSpan _readTimeout = TimeSpan.FromSeconds(10);
    private readonly Task _acceptLoop;

    private readonly TcpListener _listener;
    private readonly TaskCompletionSource<OAuthCallbackResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _state;
    private readonly CancellationTokenSource _stop = new();

    private OAuthCallbackListener(TcpListener listener, int port, string state)
    {
        _listener = listener;
        Port = port;
        _state = state;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>The port the listener is bound to.</summary>
    public int Port { get; }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptLoop;
        }
        catch (Exception)
        {
            // The loop ends with the listener; nothing it was doing matters any more.
        }

        _listener.Dispose();
        _stop.Dispose();
    }

    /// <summary>
    ///     Binds 127.0.0.1 on the first free port of <paramref name="ports" /> and starts answering requests.
    /// </summary>
    /// <exception cref="CallbackPortsBusyException">None of the ports is free.</exception>
    public static OAuthCallbackListener Start(IReadOnlyList<int> ports, string state)
    {
        ArgumentNullException.ThrowIfNull(ports);
        ArgumentException.ThrowIfNullOrEmpty(state);

        if (ports.Count == 0)
        {
            throw new ArgumentException("at least one port is needed", nameof(ports));
        }

        SocketException? last = null;
        foreach (var port in ports)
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
    public Task<OAuthCallbackResult> WaitAsync(CancellationToken cancellationToken)
    {
        return _result.Task.WaitAsync(cancellationToken);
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
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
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
                await Task.WhenAll(handlers);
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
        using (var writeTimeout = new CancellationTokenSource(_readTimeout))
        {
            readTimeout.CancelAfter(_readTimeout);
            try
            {
                var stream = client.GetStream();
                var target = await ReadRequestTargetAsync(stream, readTimeout.Token);
                await WriteAsync(stream, Answer(target), writeTimeout.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException
                                           or ObjectDisposedException)
            {
                // A connection that sends nothing (a browser's speculative one) or breaks is dropped.
            }
        }
    }

    /// <summary>
    ///     The answer to a request for <paramref name="target" /> (null for a request that is not a <c>GET</c>). A callback
    ///     with the right state and an error or a code ends the wait first.
    /// </summary>
    private CallbackAnswer Answer(string? target)
    {
        if (target is null)
        {
            return PlainText(400, "Bad Request", "Bad request");
        }

        var queryStart = target.IndexOf('?');
        var path = queryStart < 0 ? target : target[..queryStart];
        if (!string.Equals(path, _CallbackPath, StringComparison.Ordinal))
        {
            return PlainText(404, "Not Found", "Not found");
        }

        var query = ParseQuery(queryStart < 0 ? string.Empty : target[(queryStart + 1)..]);
        if (!query.TryGetValue("state", out var state) || !string.Equals(state, _state, StringComparison.Ordinal))
        {
            return PlainText(400, "Bad Request", "State mismatch");
        }

        if (query.TryGetValue("error", out var error) && !string.IsNullOrEmpty(error))
        {
            _result.TrySetResult(new OAuthCallbackResult(null, error, query.GetValueOrDefault("error_description")));

            return new CallbackAnswer(400, "Bad Request", _HtmlContentType, _ErrorPage);
        }

        if (!query.TryGetValue("code", out var code) || string.IsNullOrEmpty(code))
        {
            return PlainText(400, "Bad Request", "Missing authorization code");
        }

        _result.TrySetResult(new OAuthCallbackResult(code, null, null));

        return new CallbackAnswer(200, "OK", _HtmlContentType, _SuccessPage);
    }

    private static CallbackAnswer PlainText(int status, string reason, string body)
    {
        return new CallbackAnswer(status, reason, "text/plain", body);
    }

    /// <summary>The request target of a <c>GET</c> request line, or null for anything else.</summary>
    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[_MaxRequestBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);

            if (read == 0)
            {
                break;
            }

            length += read;

            if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0)
            {
                break;
            }
        }

        var head = Encoding.ASCII.GetString(buffer, 0, length);
        var lineEnd = head.IndexOf("\r\n", StringComparison.Ordinal);

        if (lineEnd <= 0)
        {
            return null;
        }

        var parts = head[..lineEnd].Split(' ');

        if (parts.Length != 3 || parts[0] != "GET" || !parts[2].StartsWith("HTTP/", StringComparison.Ordinal))
        {
            return null;
        }

        return parts[1].StartsWith('/') ? parts[1] : null;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            var name = Decode(equals < 0 ? pair : pair[..equals]);
            var value = equals < 0 ? string.Empty : Decode(pair[(equals + 1)..]);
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

    private static async Task WriteAsync(NetworkStream stream, CallbackAnswer answer, CancellationToken cancellationToken)
    {
        var content = Encoding.UTF8.GetBytes(answer.Body);
        var head = $"HTTP/1.1 {answer.Status} {answer.Reason}\r\nContent-Type: {answer.ContentType}\r\n" +
                   $"Content-Length: {content.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken);
        await stream.WriteAsync(content, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    /// <summary>One response the listener writes: its status line, content type and body.</summary>
    private sealed record CallbackAnswer(int Status, string Reason, string ContentType, string Body);
}
