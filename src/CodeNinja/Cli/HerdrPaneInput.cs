using System.Buffers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CodeNinja.Cli;

internal static partial class HerdrPaneInput
{
    private const string GetMethod = "pane.get";
    private const string InputMethod = "pane.send_input";
    private const string CloseMethod = "pane.close";
    private const int MaxReplyBytes = 64 * 1024;
    // Herdr 0.9.5 limits initial request lines to 1 MiB (before the newline).
    private const int MaxRequestBytes = 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    // Pass raw text: Herdr inserts one bracketed paste pair when the ready runner has enabled it.
    internal static Task<TmuxFailure?> SendAsync(
        string socketPath,
        string paneId,
        string terminalId,
        string? text,
        IReadOnlyList<string> keys,
        CancellationToken cancellationToken) => MutateAsync(socketPath, paneId, terminalId, InputMethod, text, keys, cancellationToken);

    internal static Task<TmuxFailure?> CloseAsync(string socketPath, string paneId, string terminalId, CancellationToken cancellationToken) =>
        MutateAsync(socketPath, paneId, terminalId, CloseMethod, null, [], cancellationToken);

    private static async Task<TmuxFailure?> MutateAsync(
        string socketPath,
        string paneId,
        string terminalId,
        string method,
        string? text,
        IReadOnlyList<string> keys,
        CancellationToken cancellationToken)
    {
        if ((!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) || !Path.IsPathFullyQualified(socketPath) ||
            !ValidIdentity(paneId) || !ValidIdentity(terminalId) || text?.Length > MaxRequestBytes ||
            keys.Count > 256 || keys.Any(key => string.IsNullOrEmpty(key) || key.Length > 64))
        {
            return new TmuxFailure(method, "invalid Herdr pane request");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        var token = deadline.Token;
        var attempted = false;
        try
        {
            var endpoint = new UnixDomainSocketEndPoint(socketPath);
            using var mutation = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var verification = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

            // Herdr closes each ordinary API connection after one reply. Connect the mutation socket
            // BEFORE verifying and require both sockets to have the same kernel-reported peer. A
            // restart cannot redirect the connected mutation socket to a replacement server.
            await mutation.ConnectAsync(endpoint, token);
            await verification.ConnectAsync(endpoint, token);
            var peerPid = PeerPid(mutation);
            if (peerPid <= 0 || PeerPid(verification) != peerPid)
            {
                return new TmuxFailure(method, "cannot verify the Herdr server");
            }

            using var checkedPane = await ExchangeAsync(verification, Request(GetMethod, paneId, null, []), token);
            if (!TryResult(checkedPane, GetMethod, "pane_info", out var result) ||
                !result.TryGetProperty("pane", out var pane) || !Matches(pane, "pane_id", paneId) || !Matches(pane, "terminal_id", terminalId))
            {
                return new TmuxFailure(method, "cannot verify the Herdr terminal");
            }

            var request = Request(method, paneId, text, keys);
            if (request.WrittenCount > MaxRequestBytes + 1)
            {
                return new TmuxFailure(method, "Herdr pane request is too large");
            }

            token.ThrowIfCancellationRequested();
            attempted = true;
            using var reply = await ExchangeAsync(mutation, request, token);
            return TryResult(reply, method, "ok", out _) ? null : new TmuxFailure(method, "Herdr pane operation not acknowledged");
        }
        catch (OperationCanceledException)
        {
            return new TmuxFailure(method, attempted ? "Herdr pane operation not acknowledged" : cancellationToken.IsCancellationRequested ? "canceled" : "Herdr pane operation timed out");
        }
        catch (Exception ex) when (ex is SocketException or IOException or JsonException or ArgumentException or NotSupportedException)
        {
            // No request text, socket path, raw exception or server error belongs in diagnostics.
            // An unacknowledged mutation may have succeeded. Never retry it.
            return new TmuxFailure(method, attempted ? "Herdr pane operation not acknowledged" : "cannot verify the Herdr terminal");
        }
    }

    private static bool ValidIdentity(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 128;

    private static ArrayBufferWriter<byte> Request(string method, string paneId, string? text, IReadOnlyList<string> keys)
    {
        var request = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(request, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteString("id", method);
            json.WriteString("method", method);
            json.WriteStartObject("params");
            json.WriteString("pane_id", paneId);
            if (text is not null)
            {
                json.WriteString("text", text);
            }

            if (keys.Count > 0)
            {
                json.WriteStartArray("keys");
                foreach (var key in keys)
                {
                    json.WriteStringValue(key);
                }

                json.WriteEndArray();
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }

        request.Write("\n"u8);
        return request;
    }

    private static async Task<JsonDocument?> ExchangeAsync(Socket socket, ArrayBufferWriter<byte> request, CancellationToken token)
    {
        using var stream = new NetworkStream(socket);
        await stream.WriteAsync(request.WrittenMemory, token);
        var buffer = new byte[MaxReplyBytes];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(count), token);
            if (read == 0)
            {
                break;
            }

            var newline = Array.IndexOf(buffer, (byte)'\n', count, read);
            if (newline >= 0)
            {
                return JsonDocument.Parse(buffer.AsMemory(0, newline), new JsonDocumentOptions { AllowDuplicateProperties = false });
            }

            count += read;
        }

        return null;
    }

    private static bool TryResult(JsonDocument? reply, string requestId, string type, out JsonElement result)
    {
        result = default;
        return reply is not null && Matches(reply.RootElement, "id", requestId) &&
               !reply.RootElement.TryGetProperty("error", out _) && reply.RootElement.TryGetProperty("result", out result) && Matches(result, "type", type);
    }

    private static bool Matches(JsonElement obj, string property, string expected) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);

    private static int PeerPid(Socket socket)
    {
        if (OperatingSystem.IsMacOS())
        {
            const int solLocal = 0;
            const int localPeerPid = 2;
            uint size = sizeof(int);
            return GetPeerPid(socket.SafeHandle, solLocal, localPeerPid, out var pid, ref size) == 0 && size == sizeof(int) ? pid : 0;
        }

        const int solSocket = 1;
        const int soPeerCred = 17;
        uint length = 3 * sizeof(int);
        return GetPeerCredentials(socket.SafeHandle, solSocket, soPeerCred, out var credentials, ref length) == 0 && length == 3 * sizeof(int)
            ? credentials.Pid
            : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credentials
    {
        public int Pid;
        public uint Uid;
        public uint Gid;
    }

    [LibraryImport("libc", EntryPoint = "getsockopt")]
    private static partial int GetPeerPid(SafeSocketHandle socket, int level, int name, out int pid, ref uint length);

    [LibraryImport("libc", EntryPoint = "getsockopt")]
    private static partial int GetPeerCredentials(SafeSocketHandle socket, int level, int name, out Credentials credentials, ref uint length);
}
