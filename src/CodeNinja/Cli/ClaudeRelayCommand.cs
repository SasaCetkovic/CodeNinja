using System.CommandLine;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Cli;

internal static class ClaudeRelayCommand
{
    public const string Name = "claude-relay";

    public const string HookName = "hook";

    public const string ChatOnlyBashOption = "--chat-only-bash";

    // Leave time to send a denial before Claude Code's 30-second hook timeout.
    public static readonly TimeSpan ChatOnlyBashTimeout = TimeSpan.FromSeconds(20);

    public const string NoShellReason = "error: this agent type may not run shell commands; only codeninja-chat post and codeninja-chat read are available";

    public static Command Create(IStandardStreams streams)
    {
        ArgumentNullException.ThrowIfNull(streams);

        var socket = new Option<string>("--socket") { Description = "The relay's Unix socket", Required = true };
        var token = new Option<string>("--token") { Description = "The child's token", Required = true };
        var chatOnlyBash = new Option<bool>(ChatOnlyBashOption) { Description = "Deny Bash when the relay does not answer" };
        var hook = new Command(HookName, "Pass one Claude Code hook call to CodeNinja and print its answer");
        hook.Add(socket);
        hook.Add(token);
        hook.Add(chatOnlyBash);
        hook.SetAction(async (parseResult, cancellationToken) => await RunHookAsync(
            parseResult.GetValue(socket)!,
            parseResult.GetValue(token)!,
            parseResult.GetValue(chatOnlyBash),
            streams.In,
            streams.Out,
            cancellationToken));

        var command = new Command(Name, "The hooks of an interactive claude sub-agent") { Hidden = true };
        command.Add(hook);

        return command;
    }

    internal static async Task<int> RunHookAsync(
        string socketPath,
        string token,
        bool chatOnlyBash,
        TextReader input,
        TextWriter output,
        CancellationToken cancellationToken,
        TimeSpan? chatOnlyTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        var hook = await input.ReadToEndAsync(cancellationToken);
        var gate = chatOnlyBash && IsPreToolUse(hook);
        string? reply;
        if (gate)
        {
            // Fail closed: a relay that is slow, unreachable or failing must not let Bash run.
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(chatOnlyTimeout ?? ChatOnlyBashTimeout);
                reply = await ExchangeAsync(socketPath, token, hook, timeout.Token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                reply = null;
            }

            reply ??= ClaudeRelayProtocol.Deny(NoShellReason);
        }
        else
        {
            reply = await ExchangeAsync(socketPath, token, hook, cancellationToken);
        }

        if (reply is not null)
        {
            await output.WriteAsync(reply);
            await output.FlushAsync(cancellationToken);
        }

        return 0;
    }

    internal static async Task<string?> ExchangeAsync(string socketPath, string token, string hookJson, CancellationToken cancellationToken)
    {
        try
        {
            var request = ClaudeRelayProtocol.Request(token, hookJson);
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            await stream.WriteAsync(request, cancellationToken);
            await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);
            socket.Shutdown(SocketShutdown.Send);

            return await ClaudeRelayServer.ReadLineAsync(stream, ClaudeRelayServer.MaxRequestBytes, cancellationToken) is { } line
                ? ClaudeRelayProtocol.ReadReply(line)
                : null;
        }
        catch (Exception ex) when (ex is SocketException or IOException or JsonException or ArgumentException or ObjectDisposedException)
        {
            return null;
        }
    }

    private static bool IsPreToolUse(string hookJson)
    {
        try
        {
            using var document = JsonDocument.Parse(Encoding.UTF8.GetBytes(hookJson));

            return ClaudeRelayProtocol.EventName(document.RootElement) == "PreToolUse";
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
