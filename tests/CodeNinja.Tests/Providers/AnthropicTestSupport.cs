using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Tests.Providers;

/// <summary>
/// The recorded Anthropic Messages streams under <c>Providers/Fixtures/anthropic</c>: raw <c>event:</c>/<c>data:</c>
/// text. <c>live-*</c> are captures of <c>claude-haiku-5-5</c> (2026-10-08) with a <c>read_file</c> tool; the others are
/// shaped like them, with synthetic ids and signatures and the <c>Read</c> tool.
/// </summary>
internal static class AnthropicFixtures
{
    /// <summary>The fixture's text, with <c>{{project}}</c> replaced by <paramref name="project"/>.</summary>
    public static string Read(string name, string project = "/project")
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Providers", "Fixtures", "anthropic", name + ".sse");
        return File.ReadAllText(path).Replace("{{project}}", project.Replace('\\', '/'), StringComparison.Ordinal);
    }

    /// <summary>
    /// Each <c>thinking</c> and <c>redacted_thinking</c> block the stream carries, assembled from its start and deltas,
    /// in stream order: what the client must send back.
    /// </summary>
    public static List<JsonElement> ThinkingBlocks(string sse)
    {
        var blocks = new List<JsonObject>();
        var byIndex = new Dictionary<int, JsonObject>();
        foreach (string line in sse.Split('\n'))
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            var root = JsonNode.Parse(line["data: ".Length..])!.AsObject();
            string? type = root["type"]?.GetValue<string>();
            if (type == "content_block_start" && root["content_block"]!["type"]!.GetValue<string>() is "thinking" or "redacted_thinking")
            {
                var block = root["content_block"]!.DeepClone().AsObject();
                blocks.Add(block);
                byIndex[root["index"]!.GetValue<int>()] = block;
            }
            else if (type == "content_block_delta" && byIndex.TryGetValue(root["index"]!.GetValue<int>(), out var block))
            {
                var delta = root["delta"]!;
                switch (delta["type"]!.GetValue<string>())
                {
                    case "thinking_delta":
                        block["thinking"] = block["thinking"]!.GetValue<string>() + delta["thinking"]!.GetValue<string>();
                        break;
                    case "signature_delta":
                        block["signature"] = block["signature"]!.GetValue<string>() + delta["signature"]!.GetValue<string>();
                        break;
                }
            }
        }

        return blocks.Select(b => JsonDocument.Parse(b.ToJsonString()).RootElement.Clone()).ToList();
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

    public const string Start =
        """{"type":"message_start","message":{"id":"msg_test","type":"message","role":"assistant","content":[],"usage":{"input_tokens":10,"cache_creation_input_tokens":0,"cache_read_input_tokens":0,"output_tokens":1}}}""";

    public const string Stop = """{"type":"message_stop"}""";

    /// <summary>A <c>message_delta</c> with <paramref name="stopReason"/> (a JSON value, so <c>null</c> works) and <paramref name="usage"/>.</summary>
    public static string MessageDelta(string stopReason, string usage = """{"output_tokens":2}""") =>
        $$"""{"type":"message_delta","delta":{"stop_reason":{{(stopReason == "null" ? "null" : JsonSerializer.Serialize(stopReason, TestJson.Options))}},"stop_sequence":null},"usage":{{usage}}}""";

    /// <summary>A whole stream with one text block and <paramref name="stopReason"/>.</summary>
    public static string TextStream(string text, string stopReason = "end_turn") => Events(
        Start,
        """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
        $$$"""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":{{{JsonSerializer.Serialize(text, TestJson.Options)}}}}}""",
        """{"type":"content_block_stop","index":0}""",
        MessageDelta(stopReason),
        Stop);
}

/// <summary>The Anthropic view of a request a <see cref="ResponsesHandler"/> recorded.</summary>
internal static class AnthropicRequests
{
    /// <summary>The request's <c>messages</c>.</summary>
    public static List<JsonElement> Messages(this ResponsesRequest request) =>
        request.Json().GetProperty("messages").EnumerateArray().ToList();

    /// <summary>Each message as <c>role:type,type,…</c>, so a test can compare the shape of a whole conversation.</summary>
    public static List<string> Shape(this ResponsesRequest request) =>
        request.Messages().Select(m => m.GetProperty("role").GetString() + ":" +
            string.Join(",", m.GetProperty("content").EnumerateArray().Select(b => b.GetProperty("type").GetString()))).ToList();

    /// <summary>Every content block of one type, across all messages, in order.</summary>
    public static List<JsonElement> Blocks(this ResponsesRequest request, string type) =>
        request.Messages().SelectMany(m => m.GetProperty("content").EnumerateArray())
            .Where(b => b.GetProperty("type").GetString() == type).ToList();
}
