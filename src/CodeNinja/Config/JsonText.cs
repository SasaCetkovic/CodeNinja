using System.Text.Encodings.Web;
using System.Text.Json;

namespace CodeNinja.Config;

public static class JsonText
{
    // Keep non-ASCII text readable for people and models while still escaping line breaks.
    public static readonly JsonSerializerOptions Relaxed = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = CommonJsonContext.Default
    };

    // Each component's generated JSON context needs its own mutable options.
    public static JsonSerializerOptions CreateRelaxedOptions()
    {
        return new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
    }

    public static string Quote(string? value)
    {
        return value is null ? "null" : JsonSerializer.Serialize(value, CommonJsonContext.Relaxed.String);
    }
}
