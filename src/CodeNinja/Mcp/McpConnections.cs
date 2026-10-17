using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using CodeNinja.Utilities;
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
    ToolAccess Access,
    Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<string>> Invoke);

/// <summary>
///     Records that a stdio server wrote to stderr. The payload is never captured because it may hold secrets.
///     <see cref="Server" /> is the server's display label (see <c>DisplayText</c>), not its stored name.
/// </summary>
public sealed record McpStderrDiagnostic(string Server) : IDiagnosticFields
{
    public string Reason => "server-stderr";

    public JsonObject ToJsonObject()
    {
        return new JsonObject { ["server"] = Server, ["reason"] = Reason };
    }
}

/// <summary>Owns startup connections for exactly one frozen catalog lifetime.</summary>
public sealed partial class McpConnections : IAsyncDisposable
{
    private static readonly TimeSpan _shutdownGrace = TimeSpan.FromMilliseconds(250);
    private readonly Connected[] _connections;
    private int _disposed;

    private McpConnections(Connected[] connections)
    {
        _connections = connections;
        var names = McpToolNames.Create(connections.SelectMany(c => c.Tools.Select(t => new McpToolKey(c.Server, t.Name))));
        Tools = Array.AsReadOnly(connections.SelectMany(c => c.Tools.Select(t => Describe(c, t, names)))
            .OrderBy(t => t.Name, StringComparer.Ordinal).ToArray());
    }

    public IReadOnlyList<McpToolDescriptor> Tools { get; }

    public ValueTask DisposeAsync()
    {
        return ReleaseOwnedAsync(abort: false);
    }

    private McpToolDescriptor Describe(Connected connection, McpClientTool tool, IReadOnlyDictionary<McpToolKey, string> names)
    {
        return new McpToolDescriptor(
            connection.Server,
            tool.Name,
            names[new McpToolKey(connection.Server, tool.Name)],
            tool.Description ?? "",
            tool.ProtocolTool.InputSchema.Clone(),
            EffectiveAccess(connection.Access, tool.ProtocolTool),
            (arguments, ct) => InvokeAsync(connection, tool, arguments, ct));
    }

    /// <summary>
    ///     Calls <paramref name="tool" /> for a descriptor's <see cref="McpToolDescriptor.Invoke" />: a disposed catalog throws,
    ///     and a server marked unavailable answers without a call.
    /// </summary>
    private async Task<string> InvokeAsync(Connected connection, McpClientTool tool, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref connection.Unavailable) != 0 || connection.Client.Completion.IsCompleted)
        {
            return "error: server unavailable";
        }

        return await CallToolAsync(connection, tool, arguments, ct);
    }

    /// <summary>Calls the tool on its server; every failure but the caller's cancellation is an <c>error:</c> result.</summary>
    private static async Task<string> CallToolAsync(Connected connection, McpClientTool tool, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        try
        {
            var result = await connection.Client.CallToolAsync(tool.Name, arguments, cancellationToken: ct);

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
        catch (HttpRequestException ex) when (ex.StatusCode is not null && !connection.Client.Completion.IsCompleted)
        {
            return $"error: HTTP status {(int)ex.StatusCode}";
        }
        catch (JsonException)
        {
            // Deserialization errors may contain untrusted result payloads.
            return "error: invalid MCP result";
        }
        catch (Exception ex) when (ex is ClientTransportClosedException or IOException or HttpRequestException { StatusCode: null } ||
                                   connection.Client.Completion.IsCompleted)
        {
            // Only transport-level failures (closed transport, I/O, connection-level HTTP failure)
            // or a completed client mark the server unavailable for the catalog lifetime.
            Interlocked.Exchange(ref connection.Unavailable, 1);

            return "error: server unavailable";
        }
        catch (Exception)
        {
            // Any other SDK or runtime failure (for example a POST that completed without a reply)
            // is reported with fixed text and does not disable an otherwise healthy server.
            return "error: MCP call failed";
        }
    }

    private static ToolAccess EffectiveAccess(string? access, Tool tool)
    {
        return access switch
        {
            "read" => ToolAccess.Read,
            "write" => ToolAccess.Write,
            null => tool.Annotations?.ReadOnlyHint == true ? ToolAccess.Read : ToolAccess.Exec,
            _ => ToolAccess.Exec
        };
    }

    public static async Task<McpConnections> ConnectAsync(
        string projectRoot,
        McpSettings? settings,
        Action<string>? warning = null,
        IHookDiagnostics? diagnostics = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var seconds = settings?.ConnectTimeout ?? McpSettings.DefaultConnectTimeout;

        if (seconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "MCP connect timeout must be positive");
        }

        // CancellationTokenSource timers accept at most UInt32.MaxValue - 1 milliseconds.
        var timeout = TimeSpan.FromMilliseconds(Math.Min(seconds * 1000L, uint.MaxValue - 1L));
        var startup = new Startup(projectRoot, timeout, warning, diagnostics);
        var tasks = (settings?.Servers ?? []).OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(entry => ConnectServerAsync(entry.Key, entry.Value, startup, cancellationToken)).ToArray();

        Connected?[] connected;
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
                    await ReleaseAsync(owned, abort: true);
                }
            }

            throw;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            return new McpConnections(connected.OfType<Connected>().ToArray());
        }
        catch
        {
            foreach (var owned in connected.OfType<Connected>())
            {
                await ReleaseAsync(owned, abort: true);
            }

            throw;
        }
    }

    /// <summary>
    ///     Connects one server and discovers its tools within the startup timeout; a failure is reported as a warning and a
    ///     diagnostic and yields null, and only the caller's cancellation throws.
    /// </summary>
    private static async Task<Connected?> ConnectServerAsync(string server, McpServerSettings settings, Startup startup, CancellationToken cancellationToken)
    {
        var label = DisplayText.Safe(server);

        if (UnsetVariable(settings) is { } unset)
        {
            return Omit(startup, label, $"missing environment variable '{DisplayText.Safe(unset)}'");
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(startup.Timeout);
        McpClient? client = null;
        IAsyncDisposable? ownedTransport = null;
        CancellationTokenRegistration abortHttp = default;
        try
        {
            var transport = CreateTransport(server, settings, label, startup);

            // SDK session cleanup sends an uncancelable DELETE. Closing its owned HttpClient on
            // startup cancellation also aborts cleanup, keeping failure/cancellation within budget.
            // The callback can run on the CancelAfter timer thread: it starts the disposal without blocking that
            // thread, and disposal failures never escape.
            if (transport is HttpClientTransport httpTransport)
            {
                abortHttp = budget.Token.UnsafeRegister(static state => _ = DisposeSafelyAsync((IAsyncDisposable)state!), httpTransport);
            }

            ownedTransport = transport as IAsyncDisposable;
            client = await McpClient.CreateAsync(transport, ClientOptions(startup.Timeout), cancellationToken: budget.Token);
            var tools = await DiscoverToolsAsync(client, settings, budget.Token);
            budget.CancelAfter(Timeout.InfiniteTimeSpan);
            budget.Token.ThrowIfCancellationRequested();

            return new Connected(server, client, ownedTransport, tools, settings.Access);
        }
        catch (Exception)
        {
            if (client is not null)
            {
                await ReleaseClientAsync(client, ownedTransport, budget.IsCancellationRequested);
            }
            else if (ownedTransport is not null)
            {
                await DisposeSafelyAsync(ownedTransport);
            }

            cancellationToken.ThrowIfCancellationRequested();

            return Omit(startup, label, budget.IsCancellationRequested ? "startup timed out" : "connection or tool discovery failed");
        }
        finally
        {
            await abortHttp.DisposeAsync();
        }
    }

    /// <summary>Reports why the server is left out of the catalog as a warning and a diagnostic, and yields no connection.</summary>
    private static Connected? Omit(Startup startup, string label, string reason)
    {
        startup.Warning?.Invoke($"warning: MCP server '{label}': {reason}; continuing without its tools");
        startup.Diagnostics?.Write("mcp", new JsonObject { ["server"] = label, ["reason"] = reason });

        return null;
    }

    /// <summary>The transport type a server's settings define: <c>stdio</c> without a URL, else <c>http</c>, unless set.</summary>
    private static string TransportType(McpServerSettings settings)
    {
        return settings.Type ?? (settings.Url is null ? "stdio" : "http");
    }

    private static IClientTransport CreateTransport(string server, McpServerSettings settings, string label, Startup startup)
    {
        return TransportType(settings) switch
        {
            "stdio" => CreateStdioTransport(server, settings, label, startup),
            "http" => CreateHttpTransport(server, settings, startup.Timeout),
            _ => throw new InvalidOperationException("Unsupported transport type")
        };
    }

    private static StdioClientTransport CreateStdioTransport(string server, McpServerSettings settings, string label, Startup startup)
    {
        if (string.IsNullOrWhiteSpace(settings.Command) || settings.Url is not null)
        {
            throw new InvalidOperationException("Invalid stdio definition");
        }

        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = server,
            Command = Expand(settings.Command),
            Arguments = settings.Args?.Select(Expand).ToArray(),
            EnvironmentVariables = settings.Env?.ToDictionary(p => p.Key, p => (string?)Expand(p.Value)),
            WorkingDirectory = Path.GetFullPath(startup.ProjectRoot),
            ShutdownTimeout = _shutdownGrace,

            // Untrusted stderr may contain secrets. Record its presence, never its payload.
            StandardErrorLines = _ => startup.Diagnostics?.Write("mcp", new McpStderrDiagnostic(label))
        });
    }

    private static HttpClientTransport CreateHttpTransport(string server, McpServerSettings settings, TimeSpan timeout)
    {
        if (settings.Command is not null || string.IsNullOrWhiteSpace(settings.Url))
        {
            throw new InvalidOperationException("Invalid HTTP definition");
        }

        var endpoint = new Uri(Expand(settings.Url), UriKind.Absolute);

        if (endpoint.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException("Invalid HTTP URL");
        }

        return new HttpClientTransport(new HttpClientTransportOptions
        {
            Name = server, Endpoint = endpoint, TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = settings.Headers?.ToDictionary(p => p.Key, p => Expand(p.Value)),
            ConnectionTimeout = timeout, MaxReconnectionAttempts = 0
        });
    }

    private static McpClientOptions ClientOptions(TimeSpan timeout)
    {
        return new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "CodeNinja", Version = BuildInfo.Version },
            Capabilities = new ClientCapabilities(), InitializationTimeout = timeout

            // ProtocolVersion stays unset to preserve the SDK discovery/initialize fallback.
        };
    }

    /// <summary>The server's tools that <c>tools.allow</c> and <c>tools.deny</c> keep, with unique names and valid schemas.</summary>
    private static async Task<McpClientTool[]> DiscoverToolsAsync(McpClient client, McpServerSettings settings, CancellationToken cancellationToken)
    {
        var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var filtered = tools.Where(t =>
            (settings.Tools?.Allow is null || settings.Tools.Allow.Contains(t.Name, StringComparer.Ordinal)) &&
            !(settings.Tools?.Deny?.Contains(t.Name, StringComparer.Ordinal) ?? false)).ToArray();

        if (filtered.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count() != filtered.Length)
        {
            throw new InvalidOperationException("Duplicate server tool names");
        }

        foreach (var tool in filtered)
        {
            ValidateSchemaKeys(tool.ProtocolTool.InputSchema);
        }

        return filtered;
    }

    /// <summary>
    ///     The first variable that a <c>${NAME}</c> reference names, in the values the server's transport expands, and that is
    ///     unset; null when there is none.
    /// </summary>
    private static string? UnsetVariable(McpServerSettings settings)
    {
        string?[] values = TransportType(settings) switch
        {
            "stdio" => [settings.Command, .. settings.Args ?? [], .. settings.Env?.Select(p => p.Value) ?? []],
            "http" => [settings.Url, .. settings.Headers?.Select(p => p.Value) ?? []],
            _ => []
        };

        return values.OfType<string>().SelectMany(v => EnvironmentReference().Matches(v)).Select(m => m.Groups[1].Value)
            .FirstOrDefault(name => Environment.GetEnvironmentVariable(name) is null);
    }

    /// <summary>Replaces each <c>${NAME}</c> reference with the variable's value; <see cref="UnsetVariable" /> has found every one set.</summary>
    private static string Expand(string value)
    {
        return EnvironmentReference().Replace(value, match => Environment.GetEnvironmentVariable(match.Groups[1].Value) ?? "");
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
                if (!names.Add(property.Name))
                {
                    throw new InvalidOperationException("Duplicate schema keys");
                }

                ValidateSchemaKeys(property.Value);
            }
        }
        else if (schema.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in schema.EnumerateArray())
            {
                ValidateSchemaKeys(item);
            }
        }
    }

    /// <summary>Aborts HTTP requests before session cleanup when the owning startup is canceled.</summary>
    public ValueTask AbortAsync()
    {
        return ReleaseOwnedAsync(abort: true);
    }

    private async ValueTask ReleaseOwnedAsync(bool abort)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Task.WhenAll(_connections.Select(c => ReleaseAsync(c, abort)));
    }

    private static async Task ReleaseAsync(Connected owned, bool abort = false)
    {
        await ReleaseClientAsync(owned.Client, owned.Transport, abort);
    }

    private static async Task ReleaseClientAsync(McpClient client, IAsyncDisposable? transport, bool abort)
    {
        if (abort && transport is not null)
        {
            await DisposeSafelyAsync(transport);
        }

        var cleanup = DisposeSafelyAsync(client);
        if (transport is not null && await Task.WhenAny(cleanup, Task.Delay(_shutdownGrace)) != cleanup)
        {
            await DisposeSafelyAsync(transport);
        }

        await cleanup;
        if (transport is not null)
        {
            await DisposeSafelyAsync(transport);
        }
    }

    private static async Task DisposeSafelyAsync(IAsyncDisposable owned)
    {
        try
        {
            await owned.DisposeAsync();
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

    /// <summary>What every server's startup shares: the project root stdio servers run in, the timeout and the reporting.</summary>
    private sealed record Startup(string ProjectRoot, TimeSpan Timeout, Action<string>? Warning, IHookDiagnostics? Diagnostics);
}
