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
public sealed record McpStderrDiagnostic(string Server) : IOncePerLogFields
{
    public string Reason => "server-stderr";

    /// <summary>A session log records a server's stderr once.</summary>
    string IOncePerLogFields.OncePerLogKey => Server;

    public JsonObject ToJsonObject()
    {
        return new JsonObject { ["server"] = Server, ["reason"] = Reason };
    }
}

/// <summary>Owns startup connections for exactly one frozen catalog lifetime.</summary>
public sealed partial class McpConnections : IAsyncDisposable
{
    internal static readonly TimeSpan ShutdownGrace = TimeSpan.FromMilliseconds(250);
    private readonly Connected[] _connections;
    private int _disposed;

    internal McpConnections(Connected[] connections)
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

    /// <summary>The transport type a server's settings define: <c>stdio</c> without a URL, else <c>http</c>, unless set.</summary>
    internal static string TransportType(McpServerSettings settings)
    {
        return settings.Type ?? (settings.Url is null ? "stdio" : "http");
    }

    internal static HttpClientTransport CreateHttpTransport(string server, McpServerSettings settings, TimeSpan timeout)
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

    internal static McpClientOptions ClientOptions(TimeSpan timeout)
    {
        return new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "CodeNinja", Version = BuildInfo.Version },
            Capabilities = new ClientCapabilities(), InitializationTimeout = timeout

            // ProtocolVersion stays unset to preserve the SDK discovery/initialize fallback.
        };
    }

    /// <summary>The server's tools that <c>tools.allow</c> and <c>tools.deny</c> keep, with unique names and valid schemas.</summary>
    internal static async Task<McpClientTool[]> DiscoverToolsAsync(McpClient client, McpServerSettings settings, CancellationToken cancellationToken)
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
    internal static string? UnsetVariable(McpServerSettings settings)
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
    internal static string Expand(string value)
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

    internal static async Task ReleaseAsync(Connected owned, bool abort = false)
    {
        await ReleaseClientAsync(owned.Client, owned.Transport, abort);
    }

    internal static async Task ReleaseClientAsync(McpClient client, IAsyncDisposable? transport, bool abort)
    {
        if (abort && transport is not null)
        {
            await DisposeSafelyAsync(transport);
        }

        var cleanup = DisposeSafelyAsync(client);
        if (transport is not null && await Task.WhenAny(cleanup, Task.Delay(ShutdownGrace)) != cleanup)
        {
            await DisposeSafelyAsync(transport);
        }

        await cleanup;
        if (transport is not null)
        {
            await DisposeSafelyAsync(transport);
        }
    }

    internal static async Task DisposeSafelyAsync(IAsyncDisposable owned)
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

    internal sealed record Connected(
        string Server,
        McpClient Client,
        IAsyncDisposable? Transport,
        IReadOnlyList<McpClientTool> Tools,
        string? Access)
    {
        public int Unavailable;
    }
}
