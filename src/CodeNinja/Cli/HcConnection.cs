using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Cli;

// hc connect speaks one JSON-RPC message per line. Keep one connection per runner: a server
// restart between terminal.get and terminal.send/kill must not redirect the second request.
internal sealed class HcConnection : IDisposable
{
    internal const int MaxFrame = 1024 * 1024;
    private readonly Process _client;
    private int _sequence;

    public HcConnection(string executable)
    {
        var start = new ProcessStartInfo(executable)
        {
            ArgumentList = { "connect" },
            UseShellExecute = false,
            RedirectStandardInput = true,
            StandardInputEncoding = ProcessRunner.Utf8NoBom,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        Configure(start);
        _client = Process.Start(start) ?? throw new IOException("Cannot connect to Herdr Core.");
        _ = DrainAsync(_client.StandardError.BaseStream);
    }

    internal static void Configure(ProcessStartInfo start)
    {
        // A shell may have switched HC_SESSION. A local address is only meaningful on the
        // Core that assigned it. Pass the original endpoint, not the parent's reporting identity.
        if (start.Environment.TryGetValue("HC_TERMINAL_SOCKET", out var socket) && !string.IsNullOrEmpty(socket))
        {
            if (!Path.IsPathFullyQualified(socket)) throw new IOException("Invalid Core endpoint.");
            start.Environment["HC_SOCKET"] = socket;
        }
        foreach (var key in HerdrSettings.PaneVariables) start.Environment.Remove(key);
    }

    private static async Task DrainAsync(Stream errors)
    {
        // Do not surface remote diagnostics: they may quote a prompt or a hook command.
        try { await errors.CopyToAsync(Stream.Null); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    // One request at a time under the runner's gate. Once the line can reach Core, canceling
    // hc no longer guarantees that Core won't finish the paste and send Enter.
    public bool SendDispatched { get; private set; }

    // Only the explicit not_found error means the terminal is gone. Never retry a mutation.
    public async Task<JsonElement?> CallAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        SendDispatched = false;
        cancellationToken.ThrowIfCancellationRequested();
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++_sequence, ["method"] = method, ["params"] = parameters };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, CommonJsonContext.Relaxed.JsonObject);
        if (bytes.Length > MaxFrame) throw new IOException("Core request too long.");

        // Closing the client also interrupts a blocked OS pipe, even if it ignores cancellation.
        using var cancel = cancellationToken.Register(StopClient);
        var input = _client.StandardInput.BaseStream;
        await input.WriteAsync(bytes, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        SendDispatched = method == "terminal.send";
        await input.WriteAsync("\n"u8.ToArray(), cancellationToken);
        await input.FlushAsync(cancellationToken);
        var reply = await ReadReplyAsync(_client.StandardOutput.BaseStream, cancellationToken);
        if (reply.GetProperty("jsonrpc").GetString() != "2.0" || reply.GetProperty("id").GetInt32() != _sequence) throw new JsonException();
        if (reply.TryGetProperty("error", out var error))
        {
            if (!reply.TryGetProperty("result", out _) && error.GetProperty("data").GetProperty("kind").GetString() == "not_found") return null;
            throw new IOException("Core rejected the request.");
        }

        var result = reply.GetProperty("result");
        return result.ValueKind == JsonValueKind.Object ? result : throw new JsonException();
    }

    internal static async Task<JsonElement> ReadReplyAsync(Stream output, CancellationToken cancellationToken)
    {
        var frame = new ArrayBufferWriter<byte>(8192);
        while (frame.WrittenCount < MaxFrame)
        {
            var chunk = frame.GetMemory();
            var count = await output.ReadAsync(chunk, cancellationToken);
            if (count == 0) throw new EndOfStreamException();
            var newline = chunk.Span[..count].IndexOf((byte)'\n');
            frame.Advance(count);
            if (newline < 0) continue;
            // Exactly one outstanding request; any surplus bytes are unsolicited.
            if (newline != count - 1) throw new JsonException();
            return JsonElement.Parse(frame.WrittenSpan[..^1], new JsonDocumentOptions { AllowDuplicateProperties = false });
        }

        throw new IOException("Herdr reply too long.");
    }

    private void StopClient()
    {
        // Only this bridge process belongs to us, never the server or its descendants.
        try { if (!_client.HasExited) _client.Kill(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
    }

    public void Dispose()
    {
        StopClient();
        // Synchronously acquired streams belong to the caller rather than Process.Dispose.
        _client.StandardInput.BaseStream.Dispose();
        _client.StandardOutput.Dispose();
        _client.StandardError.Dispose();
        _client.Dispose();
    }
}
