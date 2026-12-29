using System.Net;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Tests.Providers;

/// <summary>
/// The recorded Responses streams under <c>Providers/Fixtures/responses</c>: raw <c>event:</c>/<c>data:</c> text shaped
/// like the Codex source's own fixtures, with synthetic ids and encrypted content.
/// </summary>
internal static class ResponsesFixtures
{
    /// <summary>The fixture's text, with <c>{{project}}</c> replaced by <paramref name="project"/>.</summary>
    public static string Read(string name, string project = "/project")
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Providers", "Fixtures", "responses", name + ".sse");
        return File.ReadAllText(path).Replace("{{project}}", project.Replace('\\', '/'), StringComparison.Ordinal);
    }

    /// <summary>Each <c>reasoning</c> item the fixture's stream finishes, in stream order.</summary>
    public static List<JsonElement> ReasoningItems(string name)
    {
        var items = new List<JsonElement>();
        foreach (string line in Read(name).Split('\n'))
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            using var doc = JsonDocument.Parse(line["data: ".Length..]);
            var root = doc.RootElement;
            if (root.GetProperty("type").GetString() == "response.output_item.done" &&
                root.GetProperty("item").GetProperty("type").GetString() == "reasoning")
            {
                items.Add(root.GetProperty("item").Clone());
            }
        }

        return items;
    }

    /// <summary>SSE text for <paramref name="events"/>, each a JSON object whose <c>type</c> is also its event name.</summary>
    public static string Events(params string[] events)
    {
        var sse = new StringBuilder();
        foreach (string json in events)
        {
            using var doc = JsonDocument.Parse(json);
            sse.Append("event: ").Append(doc.RootElement.GetProperty("type").GetString()).Append('\n');
            sse.Append("data: ").Append(json).Append("\n\n");
        }

        return sse.ToString();
    }

    public const string Created = """{"type":"response.created","response":{"id":"resp_test","status":"in_progress"}}""";
    public const string InvalidPrompt = """{"type":"error","error":{"type":"invalid_request_error","code":"invalid_prompt","message":"Invalid prompt: your prompt was flagged as potentially violating our usage policy. Please try again with a different prompt: https://platform.openai.com/docs/guides/reasoning#advice-on-prompting"}}""";

    public static string Completed(string usage = """{"input_tokens":10,"output_tokens":2,"total_tokens":12}""") =>
        """{"type":"response.completed","response":{"id":"resp_test","status":"completed","usage":""" + usage + "}}";
}

/// <summary>One request a <see cref="ResponsesHandler"/> received.</summary>
internal sealed record ResponsesRequest(Uri Uri, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public JsonElement Json()
    {
        using var doc = JsonDocument.Parse(Body);
        return doc.RootElement.Clone();
    }

    /// <summary>The request's <c>input</c> items.</summary>
    public List<JsonElement> Input() => Json().GetProperty("input").EnumerateArray().ToList();

    /// <summary>The <c>input</c> items of one type.</summary>
    public List<JsonElement> Input(string type) => Input().Where(i => i.GetProperty("type").GetString() == type).ToList();
}

/// <summary>Answers each request with the next scripted response and records every request. No request leaves the process.</summary>
internal sealed class ResponsesHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpResponseMessage>> _responses = new();

    public ResponsesHandler(params Func<HttpResponseMessage>[] responses)
    {
        foreach (var response in responses) _responses.Enqueue(response);
    }

    /// <summary>A handler that plays one recorded stream per request.</summary>
    public static ResponsesHandler Streams(params string[] streams) =>
        new(streams.Select<string, Func<HttpResponseMessage>>(s => () => Sse(s)).ToArray());

    public List<ResponsesRequest> Requests { get; } = [];

    /// <summary>Runs after a request is recorded and before its response is produced.</summary>
    public Action<int>? OnRequest { get; set; }

    public void Enqueue(Func<HttpResponseMessage> response)
    {
        lock (_responses) _responses.Enqueue(response);
    }

    public static HttpResponseMessage Sse(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, "text/event-stream")
    };

    public static HttpResponseMessage Sse(Stream stream)
    {
        var content = new StreamContent(stream);
        content.Headers.ContentType = new("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    public static HttpResponseMessage Status(int status, string body = "", TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (retryAfter is { } delta) response.Headers.RetryAfter = new(delta);
        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in request.Headers) headers[name] = string.Join(", ", values);

        Func<HttpResponseMessage> next;
        int count;
        lock (_responses)
        {
            Requests.Add(new ResponsesRequest(request.RequestUri!, headers, body));
            count = Requests.Count;
            if (_responses.Count == 0) throw new InvalidOperationException($"unexpected request {count} to {request.RequestUri}");
            next = _responses.Dequeue();
        }

        OnRequest?.Invoke(count);
        return next();
    }
}

/// <summary>
/// A response body that arrives in parts. <see cref="BeforePart"/> runs before each part after the first is handed over,
/// which is after the reader has consumed every earlier part; a part that is null fails the read instead.
/// </summary>
internal sealed class PartStream(params string?[] parts) : Stream
{
    private int _part;
    private byte[] _current = [];
    private int _offset;

    /// <summary>Called with the index of the part about to be handed over (1 for the second part, and so on).</summary>
    public Action<int>? BeforePart { get; set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_offset == _current.Length)
        {
            if (_part == parts.Length) return 0;
            if (_part > 0) BeforePart?.Invoke(_part);
            string text = parts[_part++] ?? throw new IOException("The connection was reset.");
            _current = Encoding.UTF8.GetBytes(text);
            _offset = 0;
        }

        int n = Math.Min(count, _current.Length - _offset);
        Array.Copy(_current, _offset, buffer, offset, n);
        _offset += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        try
        {
            return Task.FromResult(Read(buffer, offset, count));
        }
        catch (Exception ex)
        {
            return Task.FromException<int>(ex);
        }
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        byte[] temp = new byte[buffer.Length];
        try
        {
            int n = Read(temp, 0, temp.Length);
            temp.AsMemory(0, n).CopyTo(buffer);
            return ValueTask.FromResult(n);
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<int>(ex);
        }
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
