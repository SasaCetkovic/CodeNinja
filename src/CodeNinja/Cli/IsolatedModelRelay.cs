using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace CodeNinja.Cli;

// Treat the entire worker (including the other end of the pipe) as untrusted. It may send a
// bounded JSON body, not an HTTP request, URL, port or headers. The gateway must itself be a
// dedicated inference endpoint; any process in the worker can spend its inference budget.
internal static class IsolatedModelRelay
{
    internal static async Task ServeAsync(Stream input, Stream output, int port, string model, CancellationToken token)
    {
        using var http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            ActivityHeadersPropagator = null
        });
        var endpoint = new Uri(FormattableString.Invariant($"http://127.0.0.1:{port}/v1/chat/completions"));
        var length = new byte[4];
        var buffer = new byte[16384];

        async Task NumberAsync(int number)
        {
            BinaryPrimitives.WriteInt32BigEndian(length, number);
            await output.WriteAsync(length, token);
        }

        while (true)
        {
            await input.ReadExactlyAsync(length, token);
            var size = BinaryPrimitives.ReadInt32BigEndian(length);
            if (size is <= 0 or > 16 * 1024 * 1024)
            {
                throw new InvalidDataException("Invalid isolation frame.");
            }

            var body = new byte[size];
            await input.ReadExactlyAsync(body, token);
            if (!Approved(body, model))
            {
                await NumberAsync(403);
                await NumberAsync(0);
                continue;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode != HttpStatusCode.OK ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                // No upstream diagnostics, cookies, redirect locations or other headers cross back.
                await NumberAsync(403);
                await NumberAsync(0);
                continue;
            }

            await NumberAsync(200);
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            while (await stream.ReadAsync(buffer, token) is > 0 and var count)
            {
                await NumberAsync(count);
                await output.WriteAsync(buffer.AsMemory(0, count), token);
            }

            await NumberAsync(0);
        }
    }

    internal static bool Approved(byte[] body, string model)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            // Do not permit extension fields that could select another provider, URL, headers or
            // credentials at a multiprovider gateway. Even differently cased aliases are rejected.
            return root.ValueKind == JsonValueKind.Object
                && root.EnumerateObject().All(p => p.Name is "model" or "messages" or "stream" or "stream_options"
                    or "temperature" or "top_p" or "top_k" or "max_tokens" or "stop" or "reasoning_effort"
                    or "parallel_tool_calls" or "tools" or "tool_choice")
                && root.TryGetProperty("model", out var name) && name.ValueKind == JsonValueKind.String && name.ValueEquals(model)
                && root.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array
                && root.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
