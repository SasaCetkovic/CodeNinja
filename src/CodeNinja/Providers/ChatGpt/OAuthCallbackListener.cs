using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CodeNinja.Providers.ChatGpt;

// Keep the authorization code out of logs.
public sealed record OAuthCallbackResult(string? Code, string? Error, string? ErrorDescription)
{
    public override string ToString()
    {
        return $"OAuthCallbackResult {{ Error = {Error}, ErrorDescription = {ErrorDescription} }}";
    }
}

// Only a matching state can end the wait; unrelated requests must not abort sign-in.
public sealed class OAuthCallbackListener : IAsyncDisposable
{
    private const string _CallbackPath = "/auth/callback";

    private const int _MaxRequestBytes = 16 * 1024;

    private const string _HtmlContentType = "text/html; charset=utf-8";

    // The token exchange hasn't run yet, so the page can't promise a successful sign-in.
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
        // Sign-in can stop the listener before the browser gets its page, so writes need a separate timeout.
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
                // Browsers can open speculative connections that never send a request.
            }
        }
    }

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

    private sealed record CallbackAnswer(int Status, string Reason, string ContentType, string Body);
}
