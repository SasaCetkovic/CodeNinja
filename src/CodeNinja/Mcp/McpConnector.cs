using CodeNinja.Config;
using CodeNinja.Utilities;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace CodeNinja.Mcp;

/// <summary>
///     Connects a session's MCP servers and logs what happens to them with its own logger: an omitted server's <c>mcp</c>
///     event, a stdio server's stderr record (its presence, never its text), and at <c>Debug</c> each connected server.
///     Each event goes to the session log of the scope the server is connected in, which its stderr reader keeps.
/// </summary>
public sealed class McpConnector(ILogger<McpConnector> logger)
{
    /// <summary>
    ///     Connects every server of <paramref name="settings" /> and discovers its tools, each within
    ///     <c>mcp.connectTimeout</c>; a server that fails is left out with a <paramref name="warning" /> and an <c>mcp</c>
    ///     event, and only the caller's cancellation throws.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The connect timeout is not positive.</exception>
    public async Task<McpConnections> ConnectAsync(
        string projectRoot,
        McpSettings? settings,
        Action<string>? warning = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var timeout = ConnectTimeout(settings);
        var tasks = (settings?.Servers ?? []).OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(entry => ConnectServerAsync(entry.Key, entry.Value, projectRoot, timeout, warning, cancellationToken)).ToArray();

        McpConnections.Connected?[] connected;
        try
        {
            connected = await Task.WhenAll(tasks);
        }
        catch
        {
            foreach (var task in tasks.Where(t => t.IsCompletedSuccessfully))
            {
                if (task.Result is { } owned)
                {
                    await McpConnections.ReleaseAsync(owned, abort: true);
                }
            }

            throw;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            return new McpConnections(connected.OfType<McpConnections.Connected>().ToArray());
        }
        catch
        {
            foreach (var owned in connected.OfType<McpConnections.Connected>())
            {
                await McpConnections.ReleaseAsync(owned, abort: true);
            }

            throw;
        }
    }

    /// <summary><c>mcp.connectTimeout</c>, or its default, as the startup budget of each server.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is not positive.</exception>
    private static TimeSpan ConnectTimeout(McpSettings? settings)
    {
        var seconds = settings?.ConnectTimeout ?? McpSettings.DefaultConnectTimeout;

        if (seconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "MCP connect timeout must be positive");
        }

        // CancellationTokenSource timers accept at most UInt32.MaxValue - 1 milliseconds.
        return TimeSpan.FromMilliseconds(Math.Min(seconds * 1000L, uint.MaxValue - 1L));
    }

    /// <summary>
    ///     Connects one server and discovers its tools within the startup timeout; a failure is reported as a warning and a
    ///     diagnostic and yields null, and only the caller's cancellation throws.
    /// </summary>
    private async Task<McpConnections.Connected?> ConnectServerAsync(
        string server,
        McpServerSettings settings,
        string projectRoot,
        TimeSpan timeout,
        Action<string>? warning,
        CancellationToken cancellationToken)
    {
        var label = DisplayText.Safe(server);

        if (McpConnections.UnsetVariable(settings) is { } unset)
        {
            return Omit(warning, label, $"missing environment variable '{DisplayText.Safe(unset)}'");
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeout);
        McpClient? client = null;
        IAsyncDisposable? ownedTransport = null;
        CancellationTokenRegistration abortHttp = default;
        try
        {
            var transport = CreateTransport(server, settings, label, projectRoot, timeout);

            // SDK session cleanup sends an uncancelable DELETE. Closing its owned HttpClient on
            // startup cancellation also aborts cleanup, keeping failure/cancellation within budget.
            // The callback can run on the CancelAfter timer thread: it starts the disposal without blocking that
            // thread, and disposal failures never escape.
            if (transport is HttpClientTransport httpTransport)
            {
                abortHttp = budget.Token.UnsafeRegister(static state => _ = McpConnections.DisposeSafelyAsync((IAsyncDisposable)state!), httpTransport);
            }

            ownedTransport = transport as IAsyncDisposable;
            client = await McpClient.CreateAsync(transport, McpConnections.ClientOptions(timeout), cancellationToken: budget.Token);
            var tools = await McpConnections.DiscoverToolsAsync(client, settings, budget.Token);
            budget.CancelAfter(Timeout.InfiniteTimeSpan);
            budget.Token.ThrowIfCancellationRequested();
            logger.McpServerConnected(label, tools.Length);

            return new McpConnections.Connected(server, client, ownedTransport, tools, settings.Access);
        }
        catch (Exception)
        {
            if (client is not null)
            {
                await McpConnections.ReleaseClientAsync(client, ownedTransport, budget.IsCancellationRequested);
            }
            else if (ownedTransport is not null)
            {
                await McpConnections.DisposeSafelyAsync(ownedTransport);
            }

            cancellationToken.ThrowIfCancellationRequested();

            return Omit(warning, label, budget.IsCancellationRequested ? "startup timed out" : "connection or tool discovery failed");
        }
        finally
        {
            await abortHttp.DisposeAsync();
        }
    }

    /// <summary>Reports why the server is left out of the catalog as a warning and a diagnostic, and yields no connection.</summary>
    private McpConnections.Connected? Omit(Action<string>? warning, string label, string reason)
    {
        warning?.Invoke($"warning: MCP server '{label}': {reason}; continuing without its tools");
        logger.McpServerOmitted(label, reason);

        return null;
    }

    private IClientTransport CreateTransport(string server, McpServerSettings settings, string label, string projectRoot, TimeSpan timeout)
    {
        return McpConnections.TransportType(settings) switch
        {
            "stdio" => CreateStdioTransport(server, settings, label, projectRoot),
            "http" => McpConnections.CreateHttpTransport(server, settings, timeout),
            _ => throw new InvalidOperationException("Unsupported transport type")
        };
    }

    private StdioClientTransport CreateStdioTransport(string server, McpServerSettings settings, string label, string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(settings.Command) || settings.Url is not null)
        {
            throw new InvalidOperationException("Invalid stdio definition");
        }

        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = server,
            Command = McpConnections.Expand(settings.Command),
            Arguments = settings.Args?.Select(McpConnections.Expand).ToArray(),
            EnvironmentVariables = settings.Env?.ToDictionary(p => p.Key, p => (string?)McpConnections.Expand(p.Value)),
            WorkingDirectory = Path.GetFullPath(projectRoot),
            ShutdownTimeout = McpConnections.ShutdownGrace,

            // Untrusted stderr may contain secrets. Record its presence, never its payload.
            StandardErrorLines = _ => logger.McpServerStderr(new McpStderrDiagnostic(label))
        });
    }
}
