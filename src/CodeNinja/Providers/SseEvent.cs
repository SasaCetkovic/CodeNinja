using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace CodeNinja.Providers;

// Parsing JSON objects directly avoids transcoding each event to a string and back.
internal sealed class SseEvent : IDisposable
{
    private JsonDocument? _json;

    private SseEvent(string eventType, JsonDocument? json, string? text)
    {
        EventType = eventType;
        _json = json;
        Text = text;
    }

    public string EventType { get; }

    // Null means the payload was parsed as JSON, not that the event was blank.
    public string? Text { get; }

    public bool IsBlank => Text is not null && string.IsNullOrWhiteSpace(Text);

    public bool IsDone => Text is not null && string.Equals(Text.Trim(), "[DONE]", StringComparison.Ordinal);

    public void Dispose()
    {
        _json?.Dispose();
        _json = null;
    }

    /// <summary>The event owns the document. Clone any elements needed after disposal.</summary>
    public JsonDocument Json()
    {
        return _json ??= JsonDocument.Parse(Text ?? string.Empty);
    }

    public static SseEvent Parse(string eventType, ReadOnlySpan<byte> data)
    {
        // Chat Completions quotes the original error text, even when it's valid JSON.
        var start = data.IndexOfAnyExcept(" \t\r\n"u8);
        if (start >= 0 && data[start] == (byte)'{' && Utf8.IsValid(data) &&
            !string.Equals(eventType, "error", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return new SseEvent(eventType, JsonDocument.Parse(data.ToArray()), null);
            }
            catch (JsonException)
            {
                // Malformed: the string path reports it with the same message as before.
            }
        }

        return new SseEvent(eventType, null, Encoding.UTF8.GetString(data));
    }
}
