using System.CommandLine;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Cli;

/// <summary>
///     The hidden <c>codeninja claude-relay hook --socket &lt;path&gt; --token &lt;token&gt; [--chat-only-bash]</c> command,
///     the Claude Code hook of an interactive <c>claude</c> child (<see cref="ClaudeHookSettings" />): it reads the hook's
///     JSON on stdin, sends <c>{"token":…,"hook":&lt;it&gt;}</c> to the relay (<see cref="ClaudeRelayServer" />) as one line,
///     reads the one-line reply <c>{"output":…}</c>, prints a non-null output and exits 0. It fails open: a relay it cannot
///     reach, a reply it cannot read, input that is not JSON and a null output print nothing, and it still exits 0. The one
///     exception is a <c>PreToolUse</c> call with <c>--chat-only-bash</c>, where <c>Bash</c> serves the session chat alone:
///     then a relay that does not answer within <see cref="ChatOnlyBashTimeout" /> (inside Claude Code's 30 s hook timeout),
///     answers nothing or fails in any way prints the deny reply for "no shell commands" (<see cref="NoShellReason" />). It
///     loads no settings and starts no session.
/// </summary>
internal static class ClaudeRelayCommand
{
    /// <summary>The command's name.</summary>
    public const string Name = "claude-relay";

    /// <summary>The name of its one subcommand.</summary>
    public const string HookName = "hook";

    /// <summary>The option that makes an unanswered <c>PreToolUse</c> deny <c>Bash</c>.</summary>
    public const string ChatOnlyBashOption = "--chat-only-bash";

    /// <summary>How long a <c>--chat-only-bash</c> <c>PreToolUse</c> waits for the relay before it denies.</summary>
    public static readonly TimeSpan ChatOnlyBashTimeout = TimeSpan.FromSeconds(20);

    /// <summary>The result of a shell command a type without <c>Bash</c> tries.</summary>
    public const string NoShellReason = "error: this agent type may not run shell commands; only codeninja-chat post and codeninja-chat read are available";

    /// <summary>Builds the hidden command over the process's standard streams.</summary>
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

    /// <summary>
    ///     The hook: reads <paramref name="input" /> to its end, asks the relay, prints its output; always 0. A
    ///     <c>--chat-only-bash</c> <c>PreToolUse</c> asks under <paramref name="chatOnlyTimeout" />
    ///     (<see cref="ChatOnlyBashTimeout" /> when null), and denies when the answer does not come.
    /// </summary>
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

    /// <summary>
    ///     Sends <paramref name="hookJson" /> under <paramref name="token" /> to the relay at <paramref name="socketPath" />
    ///     and returns its output; null when the relay answers none, cannot be reached or answers nothing readable, or when
    ///     <paramref name="hookJson" /> is not JSON.
    /// </summary>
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

    /// <summary>Whether <paramref name="hookJson" /> is a <c>PreToolUse</c> call.</summary>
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
