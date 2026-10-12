using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CodeNinja.Mcp;

/// <summary>A frozen, raw MCP tool identity and invocation route. CLI/Tools owns schema composition.</summary>
public sealed record McpToolDescriptor(
    string Server,
    string RawName,
    string Name,
    string Description,
    JsonElement InputSchema,
    string Access,
    Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<string>> Invoke);

/// <summary>
///     Records that a stdio server wrote to stderr. The payload is never captured because it may hold secrets.
///     <see cref="Server" /> is the server's display label (see <c>DisplayText</c>), not its stored name.
/// </summary>
public sealed record McpStderrDiagnostic(string Server)
{
    public string Reason => "server-stderr";
}

/// <summary>Owns startup connections for exactly one frozen catalog lifetime.</summary>
public sealed partial class McpConnections : IAsyncDisposable
{
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromMilliseconds(250);
    private readonly Connected[] _connections;
    private int _disposed;

    private McpConnections(Connected[] connections)
    {
        _connections = connections;
        var names = McpToolNames.Create(connections.SelectMany(c => c.Tools.Select(t => (c.Server, t.Name))));
        Tools = Array.AsReadOnly(connections.SelectMany(c => c.Tools.Select(t =>
            new McpToolDescriptor(c.Server, t.Name, names[(c.Server, t.Name)], t.Description ?? "",
                t.ProtocolTool.InputSchema.Clone(), EffectiveAccess(c.Access, t.ProtocolTool), async (arguments, ct) =>
                {
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                    ct.ThrowIfCancellationRequested();

                    if (Volatile.Read(ref c.Unavailable) != 0 || c.Client.Completion.IsCompleted)
                        return "error: server unavailable";

                    try
                    {
                        var result = await c.Client.CallToolAsync(t.Name, arguments, cancellationToken: ct).ConfigureAwait(false);

                        return McpResultFormatter.Format(result);
                    }
                    catch (Exception) when (ct.IsCancellationRequested)
                    {
                        ct.ThrowIfCancellationRequested();

                        throw;
                    }
                    catch (McpProtocolException ex)
                    {
                        // A remote JSON-RPC rejection does not close the connection. Never include
                        // SDK exception messages, which can carry endpoint/header/transport secrets.
                        return $"error: remote protocol error ({(int)ex.ErrorCode})";
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode is not null && !c.Client.Completion.IsCompleted)
                    {
                        return $"error: HTTP status {(int)ex.StatusCode}";
                    }
                    catch (JsonException)
                    {
                        // Deserialization errors may contain untrusted result payloads.
                        return "error: invalid MCP result";
                    }
                    catch (Exception ex) when (ex is ClientTransportClosedException or IOException or HttpRequestException { StatusCode: null } ||
                                               c.Client.Completion.IsCompleted)
                    {
                        // Only transport-level failures (closed transport, I/O, connection-level HTTP failure)
                        // or a completed client mark the server unavailable for the catalog lifetime.
                        Interlocked.Exchange(ref c.Unavailable, 1);

                        return "error: server unavailable";
                    }
                    catch (Exception)
                    {
                        // Any other SDK or runtime failure (for example a POST that completed without a reply)
                        // is reported with fixed text and does not disable an otherwise healthy server.
                        return "error: MCP call failed";
                    }
                }))).OrderBy(t => t.Name, StringComparer.Ordinal).ToArray());
    }

    public IReadOnlyList<McpToolDescriptor> Tools { get; }

    public ValueTask DisposeAsync()
    {
        return ReleaseOwnedAsync(false);
    }

    private static string EffectiveAccess(string? access, Tool tool)
    {
        return access switch
        {
            "read" or "write" or "exec" => access,
            null => tool.Annotations?.ReadOnlyHint == true ? "read" : "exec",
            _ => "exec"
        };
    }

    public static Task<McpConnections> ConnectAsync(string projectRoot, McpSettings? settings,
        Action<string>? warning = null, IHookDiagnostics? diagnostics = null, CancellationToken cancellationToken = default)
    {
        return ConnectCoreAsync(projectRoot, settings, warning, diagnostics, options => new HttpClientTransport(options), cancellationToken);
    }

    // Test seam (reached by reflection): production always builds the SDK HttpClientTransport.
    private static async Task<McpConnections> ConnectCoreAsync(string projectRoot, McpSettings? settings,
        Action<string>? warning, IHookDiagnostics? diagnostics,
        Func<HttpClientTransportOptions, IClientTransport> httpTransportFactory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var seconds = settings?.ConnectTimeout ?? McpSettings.DefaultConnectTimeout;

        if (seconds <= 0) throw new ArgumentOutOfRangeException(nameof(settings), "MCP connect timeout must be positive");

        // CancellationTokenSource timers accept at most UInt32.MaxValue - 1 milliseconds.
        var timeout = TimeSpan.FromMilliseconds(Math.Min(seconds * 1000L, uint.MaxValue - 1L));
        var tasks = (settings?.Servers ?? []).OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(entry => ConnectServerAsync(entry.Key, entry.Value, projectRoot, timeout,
                warning, diagnostics, httpTransportFactory, cancellationToken)).ToArray();

        Connected?[] connected;
        try
        {
            connected = await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            foreach (var task in tasks.Where(t => t.IsCompletedSuccessfully))
                if (task.Result is { } owned)
                    await ReleaseAsync(owned, true).ConfigureAwait(false);

            throw;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            return new McpConnections(connected.OfType<Connected>().ToArray());
        }
        catch
        {
            foreach (var owned in connected.OfType<Connected>()) await ReleaseAsync(owned, true).ConfigureAwait(false);

            throw;
        }
    }

    private static async Task<Connected?> ConnectServerAsync(string server, McpServerSettings settings, string root,
        TimeSpan timeout, Action<string>? warning, IHookDiagnostics? diagnostics,
        Func<HttpClientTransportOptions, IClientTransport> httpTransportFactory, CancellationToken cancellationToken)
    {
        var label = DisplayText.Safe(server);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeout);
        McpClient? client = null;
        IAsyncDisposable? ownedTransport = null;
        CancellationTokenRegistration abortHttp = default;
        try
        {
            IClientTransport transport;
            var type = settings.Type ?? (settings.Url is null ? "stdio" : "http");
            if (type == "stdio")
            {
                if (string.IsNullOrWhiteSpace(settings.Command) || settings.Url is not null)
                    throw new InvalidOperationException("Invalid stdio definition");

                transport = new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = server,
                    Command = Expand(settings.Command),
                    Arguments = settings.Args?.Select(Expand).ToArray(),
                    EnvironmentVariables = settings.Env?.ToDictionary(p => p.Key, p => (string?)Expand(p.Value)),
                    WorkingDirectory = Path.GetFullPath(root),
                    ShutdownTimeout = ShutdownGrace,

                    // Untrusted stderr may contain secrets. Record its presence, never its payload.
                    StandardErrorLines = _ => diagnostics?.Write("mcp", new McpStderrDiagnostic(label))
                });
            }
            else if (type == "http")
            {
                if (settings.Command is not null || string.IsNullOrWhiteSpace(settings.Url))
                    throw new InvalidOperationException("Invalid HTTP definition");

                var endpoint = new Uri(Expand(settings.Url), UriKind.Absolute);

                if (endpoint.Scheme is not ("http" or "https")) throw new InvalidOperationException("Invalid HTTP URL");
                transport = httpTransportFactory(new HttpClientTransportOptions
                {
                    Name = server, Endpoint = endpoint, TransportMode = HttpTransportMode.StreamableHttp,
                    AdditionalHeaders = settings.Headers?.ToDictionary(p => p.Key, p => Expand(p.Value)),
                    ConnectionTimeout = timeout, MaxReconnectionAttempts = 0
                });

                // SDK session cleanup sends an uncancelable DELETE. Closing its owned HttpClient on
                // startup cancellation also aborts cleanup, keeping failure/cancellation within budget.
                // The callback can run on the CancelAfter timer thread: it starts the disposal without blocking that
                // thread, and disposal failures never escape.
                if (transport is IAsyncDisposable httpTransport)
                    abortHttp = budget.Token.UnsafeRegister(static state => _ = DisposeSafelyAsync((IAsyncDisposable)state!), httpTransport);
            }
            else
            {
                throw new InvalidOperationException("Unsupported transport type");
            }

            ownedTransport = transport as IAsyncDisposable;
            client = await McpClient.CreateAsync(transport, new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "CodeNinja", Version = "0.1.0" },
                Capabilities = new ClientCapabilities(), InitializationTimeout = timeout

                // ProtocolVersion stays unset to preserve the SDK discovery/initialize fallback.
            }, cancellationToken: budget.Token).ConfigureAwait(false);

            var tools = await client.ListToolsAsync(cancellationToken: budget.Token).ConfigureAwait(false);
            budget.Token.ThrowIfCancellationRequested();
            var filtered = tools.Where(t =>
                (settings.Tools?.Allow is null || settings.Tools.Allow.Contains(t.Name, StringComparer.Ordinal)) &&
                !(settings.Tools?.Deny?.Contains(t.Name, StringComparer.Ordinal) ?? false)).ToArray();

            if (filtered.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count() != filtered.Length)
                throw new InvalidOperationException("Duplicate server tool names");

            foreach (var tool in filtered) ValidateSchemaKeys(tool.ProtocolTool.InputSchema);
            budget.CancelAfter(Timeout.InfiniteTimeSpan);
            budget.Token.ThrowIfCancellationRequested();

            return new Connected(server, client, ownedTransport, filtered, settings.Access);
        }
        catch (Exception ex)
        {
            if (client is not null) await ReleaseClientAsync(client, ownedTransport, budget.IsCancellationRequested).ConfigureAwait(false);
            else if (ownedTransport is not null) await DisposeSafelyAsync(ownedTransport).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            var reason = ex is MissingVariableException variable ? $"missing environment variable '{variable.Variable}'"
                : budget.IsCancellationRequested ? "startup timed out" : "connection or tool discovery failed";

            warning?.Invoke($"warning: MCP server '{label}': {reason}; continuing without its tools");
            diagnostics?.Write("mcp", new { server = label, reason });

            return null;
        }
        finally
        {
            abortHttp.Dispose();
        }
    }

    private static string Expand(string value)
    {
        return EnvironmentReference().Replace(value, match =>
            Environment.GetEnvironmentVariable(match.Groups[1].Value) ?? throw new MissingVariableException(DisplayText.Safe(match.Groups[1].Value)));
    }

    [GeneratedRegex(@"\$\{([^}]+)\}")]
    private static partial Regex EnvironmentReference();

    // JsonNode canonicalization rejects duplicate object keys. Validate recursively while failures
    // are still isolated to this server; MCP must not depend on the Tools canonicalizer.
    private static void ValidateSchemaKeys(JsonElement schema)
    {
        if (schema.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in schema.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidOperationException("Duplicate schema keys");
                ValidateSchemaKeys(property.Value);
            }
        }
        else if (schema.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in schema.EnumerateArray()) ValidateSchemaKeys(item);
        }
    }

    /// <summary>Aborts HTTP requests before session cleanup when the owning startup is canceled.</summary>
    public ValueTask AbortAsync()
    {
        return ReleaseOwnedAsync(true);
    }

    private async ValueTask ReleaseOwnedAsync(bool abort)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await Task.WhenAll(_connections.Select(c => ReleaseAsync(c, abort))).ConfigureAwait(false);
    }

    private static async Task ReleaseAsync(Connected owned, bool abort = false)
    {
        await ReleaseClientAsync(owned.Client, owned.Transport, abort).ConfigureAwait(false);
    }

    private static async Task ReleaseClientAsync(McpClient client, IAsyncDisposable? transport, bool abort)
    {
        if (abort && transport is not null) await DisposeSafelyAsync(transport).ConfigureAwait(false);
        var cleanup = DisposeSafelyAsync(client);
        if (transport is not null && await Task.WhenAny(cleanup, Task.Delay(ShutdownGrace)).ConfigureAwait(false) != cleanup)
            await DisposeSafelyAsync(transport).ConfigureAwait(false);

        await cleanup.ConfigureAwait(false);
        if (transport is not null) await DisposeSafelyAsync(transport).ConfigureAwait(false);
    }

    private static async Task DisposeSafelyAsync(IAsyncDisposable owned)
    {
        try
        {
            await owned.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            /* Cleanup must not mask cancellation or prevent healthy peers from being released. */
        }
    }

    private sealed record Connected(
        string Server,
        McpClient Client,
        IAsyncDisposable? Transport,
        IReadOnlyList<McpClientTool> Tools,
        string? Access)
    {
        public int Unavailable;
    }

    private sealed class MissingVariableException(string variable) : Exception
    {
        public string Variable { get; } = variable;
    }
}