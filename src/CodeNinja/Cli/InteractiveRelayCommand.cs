using System.CommandLine;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Cli;

internal static class InteractiveRelayCommand
{
    public const string Name = "interactive-relay";

    public const string HookName = "hook";

    public const int TimeoutSeconds = 30;

    // Stop needs longer because it waits for the SubagentStop hooks.
    public const int StopTimeoutSeconds = 600;

    public const string ChatOnlyBashOption = "--chat-only-bash";

    // Leave time to send a denial before Claude Code's 30-second hook timeout.
    public static readonly TimeSpan ChatOnlyBashTimeout = TimeSpan.FromSeconds(20);

    public const string NoShellReason = "error: this agent type may not run shell commands; only codeninja-chat commands are available";

    public static Command Create(IStandardStreams streams)
    {
        ArgumentNullException.ThrowIfNull(streams);

        var socket = new Option<string>("--socket") { Description = "The relay's Unix socket", Required = true };
        var token = new Option<string>("--token") { Description = "The child's token", Required = true };
        var chatOnlyBash = new Option<bool>(ChatOnlyBashOption) { Description = "Deny Bash when the relay does not answer" };
        var hook = new Command(HookName, "Pass one interactive sub-agent hook call to CodeNinja and print its answer");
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

        var command = new Command(Name, "The hooks of an interactive sub-agent") { Hidden = true };
        // Already-running Claude sessions may have the old command in their hook settings.
        command.Aliases.Add("claude-relay");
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

            reply ??= InteractiveRelayProtocol.Deny(NoShellReason);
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
            var request = InteractiveRelayProtocol.Request(token, hookJson);
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            await stream.WriteAsync(request, cancellationToken);
            await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);
            socket.Shutdown(SocketShutdown.Send);

            return await InteractiveRelayServer.ReadLineAsync(stream, InteractiveRelayServer.MaxRequestBytes, cancellationToken) is { } line
                ? InteractiveRelayProtocol.ReadReply(line)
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

            return InteractiveRelayProtocol.EventName(document.RootElement) == "PreToolUse";
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
