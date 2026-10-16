using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace CodeNinja.Providers;

/// <summary>
///     One SSE event's data, read from the UTF-8 stream once (A17): a JSON object is parsed straight from its bytes, with
///     no transcoding to a string and back; any other data (blank, <c>[DONE]</c>, an <c>error</c> event, malformed or
///     invalid UTF-8 text) is decoded as the in-box string parser decodes it, so the clients treat it exactly as before.
/// </summary>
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

    /// <summary>The data as text; null for a JSON object that was parsed from its bytes.</summary>
    public string? Text { get; }

    /// <summary>Whether the data is blank (null, empty or whitespace).</summary>
    public bool IsBlank => Text is not null && string.IsNullOrWhiteSpace(Text);

    /// <summary>Whether the data is the <c>[DONE]</c> sentinel.</summary>
    public bool IsDone => Text is not null && string.Equals(Text.Trim(), "[DONE]", StringComparison.Ordinal);

    public void Dispose()
    {
        _json?.Dispose();
        _json = null;
    }

    /// <summary>The data as a JSON document, parsed once and owned by this event.</summary>
    /// <exception cref="JsonException">The data is not JSON.</exception>
    public JsonDocument Json()
    {
        return _json ??= JsonDocument.Parse(Text ?? string.Empty);
    }

    /// <summary>The <see cref="System.Net.ServerSentEvents.SseItemParser{T}" /> of every protocol client.</summary>
    public static SseEvent Parse(string eventType, ReadOnlySpan<byte> data)
    {
        // A JSON object opens with '{' after JSON whitespace; anything else keeps the string path. An error event keeps its
        // text, which the chat-completions client quotes.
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
