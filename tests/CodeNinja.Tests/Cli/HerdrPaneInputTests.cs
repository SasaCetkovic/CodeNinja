using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Tests.Session;

namespace CodeNinja.Tests.Cli;

public sealed class HerdrPaneInputTests
{
    private const string PaneId = "w1:p2";
    private const string TerminalId = "term_original";
    private const string CheckedPane = """{"id":"pane.get","result":{"type":"pane_info","pane":{"pane_id":"w1:p2","terminal_id":"term_original"}}}""";
    private const string Prompt = "one \"quoted\" line\n另一个 line\t\uD83C\uDF33";

    [PlatformFact(Needs.Unix)]
    public async Task SendsExactTextAndOrderedKeysInOneRequestOnlyAfterVerification()
    {
        using var server = new ApiSocket();
        string[] keys = ["Escape", "Up", "Down", "1", "T", "Enter"];
        var send = HerdrPaneInput.SendAsync(server.Path, PaneId, TerminalId, Prompt, keys, server.Token);
        using var mutation = await server.AcceptAsync();
        using var verification = await server.AcceptAsync();
        await CheckQueryAsync(verification, server.Token);
        Assert.False(mutation.Poll(0, SelectMode.SelectRead));
        await ReplyAsync(verification, CheckedPane, server.Token);

        using var request = await ReadAsync(mutation, server.Token);
        Assert.Equal("pane.send_input", request.RootElement.GetProperty("method").GetString());
        var parameters = request.RootElement.GetProperty("params");
        Assert.Equal(PaneId, parameters.GetProperty("pane_id").GetString());
        Assert.Equal(Prompt, parameters.GetProperty("text").GetString());
        Assert.Equal(keys, parameters.GetProperty("keys").EnumerateArray().Select(key => key.GetString()));
        await ReplyAsync(mutation, """{"id":"pane.send_input","result":{"type":"ok"}}""", server.Token);
        Assert.Null(await send);
        Assert.False(server.ConnectedClientWaiting);
    }

    [PlatformFact(Needs.Unix)]
    public async Task CloseUsesTheSameIdentityCheckAndSendsNoText()
    {
        using var server = new ApiSocket();
        var close = HerdrPaneInput.CloseAsync(server.Path, PaneId, TerminalId, server.Token);
        using var mutation = await server.AcceptAsync();
        using var verification = await server.AcceptAsync();
        await CheckQueryAsync(verification, server.Token);
        Assert.False(mutation.Poll(0, SelectMode.SelectRead));
        await ReplyAsync(verification, CheckedPane, server.Token);

        using var request = await ReadAsync(mutation, server.Token);
        Assert.Equal("pane.close", request.RootElement.GetProperty("method").GetString());
        var parameters = request.RootElement.GetProperty("params");
        Assert.Equal(PaneId, parameters.GetProperty("pane_id").GetString());
        Assert.Single(parameters.EnumerateObject());
        await ReplyAsync(mutation, """{"id":"pane.close","result":{"type":"ok"}}""", server.Token);
        Assert.Null(await close);
    }

    [PlatformFact(Needs.Unix)]
    public async Task StaleOrUntrustedVerificationCannotReachTheMutationSocket()
    {
        var invalidReplies = new[]
        {
            CheckedPane.Replace(TerminalId, "term_restarted", StringComparison.Ordinal),
            CheckedPane.Replace(PaneId, "w1:p3", StringComparison.Ordinal),
            CheckedPane.Replace("pane.get", "wrong-request", StringComparison.Ordinal),
            CheckedPane.Replace("pane_info", "ok", StringComparison.Ordinal),
            CheckedPane.Replace("\"terminal_id\"", "\"other\"", StringComparison.Ordinal),
            CheckedPane.Replace("\"terminal_id\":", "\"terminal_id\":\"uncertain\",\"terminal_id\":", StringComparison.Ordinal),
            """{"id":"pane.get","error":{"message":"PRIVATE SERVER ERROR"}}""",
            "[invalid"
        };
        foreach (var reply in invalidReplies.Select(line => line + '\n').Append(new string('x', 64 * 1024)))
        {
            using var server = new ApiSocket();
            var send = HerdrPaneInput.SendAsync(server.Path, PaneId, TerminalId, Prompt, ["Enter"], server.Token);
            using var mutation = await server.AcceptAsync();
            using var verification = await server.AcceptAsync();
            await CheckQueryAsync(verification, server.Token);
            using var stream = new NetworkStream(verification);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(reply), server.Token);

            var failure = Assert.IsType<TmuxFailure>(await send);
            Assert.Equal("cannot verify the Herdr terminal", failure.Error);
            Assert.Equal(0, await mutation.ReceiveAsync(new byte[1], SocketFlags.None, server.Token));
            Assert.False(server.ConnectedClientWaiting);
        }
    }

    [PlatformFact(Needs.Unix)]
    public async Task AmbiguousMutationDoesNotReconnectAndNeverCopiesServerErrors()
    {
        using var server = new ApiSocket();
        var send = HerdrPaneInput.SendAsync(server.Path, PaneId, TerminalId, Prompt, ["Enter"], server.Token);
        using var mutation = await server.AcceptAsync();
        using var verification = await server.AcceptAsync();
        await CheckQueryAsync(verification, server.Token);
        await ReplyAsync(verification, CheckedPane, server.Token);
        using var request = await ReadAsync(mutation, server.Token);
        await ReplyAsync(mutation, """{"id":"pane.send_input","error":{"message":"PRIVATE SERVER ERROR"}}""", server.Token);

        var failure = Assert.IsType<TmuxFailure>(await send);
        Assert.Equal("Herdr pane operation not acknowledged", failure.Error);
        Assert.False(server.ConnectedClientWaiting);
    }

    [PlatformFact(Needs.Unix)]
    public async Task ClosingTheOriginalConnectionDoesNotSendInputToAReplacementServer()
    {
        using var server = new ApiSocket();
        var send = HerdrPaneInput.SendAsync(server.Path, PaneId, TerminalId, Prompt, ["Enter"], server.Token);
        using var mutation = await server.AcceptAsync();
        using var verification = await server.AcceptAsync();
        await CheckQueryAsync(verification, server.Token);
        mutation.Dispose();
        using var replacement = server.Rebind();
        await ReplyAsync(verification, CheckedPane, server.Token);

        var failure = Assert.IsType<TmuxFailure>(await send);
        Assert.Equal("Herdr pane operation not acknowledged", failure.Error);
        Assert.False(replacement.Poll(0, SelectMode.SelectRead));
    }

    [PlatformFact(Needs.Unix)]
    public async Task SilentPeerTimesOutWithoutReceivingText()
    {
        using var server = new ApiSocket();
        var send = HerdrPaneInput.SendAsync(server.Path, PaneId, TerminalId, Prompt, ["Enter"], CancellationToken.None);
        using var mutation = await server.AcceptAsync();
        using var verification = await server.AcceptAsync();
        await CheckQueryAsync(verification, server.Token);

        var failure = Assert.IsType<TmuxFailure>(await send.WaitAsync(server.Token));
        Assert.Equal("Herdr pane operation timed out", failure.Error);
        Assert.Equal(0, await mutation.ReceiveAsync(new byte[1], SocketFlags.None, server.Token));
    }

    private static async Task CheckQueryAsync(Socket socket, CancellationToken token)
    {
        using var request = await ReadAsync(socket, token);
        Assert.Equal("pane.get", request.RootElement.GetProperty("method").GetString());
        var parameters = request.RootElement.GetProperty("params");
        Assert.Equal(PaneId, parameters.GetProperty("pane_id").GetString());
        Assert.Single(parameters.EnumerateObject());
    }

    private static async Task<JsonDocument> ReadAsync(Socket socket, CancellationToken token)
    {
        using var stream = new NetworkStream(socket);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return JsonDocument.Parse(Assert.IsType<string>(await reader.ReadLineAsync(token)));
    }

    private static async Task ReplyAsync(Socket socket, string json, CancellationToken token)
    {
        using var stream = new NetworkStream(socket);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(json + '\n'), token);
    }

    private sealed class ApiSocket : IDisposable
    {
        private readonly string _root = System.IO.Path.Combine("/tmp", "cn-" + Guid.NewGuid().ToString("N"));
        private readonly Socket _listener;
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(10));

        internal ApiSocket()
        {
            Directory.CreateDirectory(_root);
            _listener = Bind();
        }

        internal string Path => System.IO.Path.Combine(_root, "api.sock");
        internal CancellationToken Token => _deadline.Token;
        internal bool ConnectedClientWaiting => _listener.Poll(0, SelectMode.SelectRead);
        internal ValueTask<Socket> AcceptAsync() => _listener.AcceptAsync(Token);

        internal Socket Rebind()
        {
            File.Delete(Path);
            return Bind();
        }

        private Socket Bind()
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(Path));
            socket.Listen(4);
            return socket;
        }

        public void Dispose()
        {
            _listener.Dispose();
            _deadline.Dispose();
            Directory.Delete(_root, true);
        }
    }
}
