using System.Globalization;
using System.Text.Json.Nodes;

namespace CodeNinja.Config;

public static class DiagnosticState
{
    private const string _OriginalFormat = "{OriginalFormat}";

    // Pass records through intact so the sink can inspect their type.
    public static void WriteTo<TState>(IDiagnosticsSink sink, string kind, TState state)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var pairs = Pairs(state);
        if (pairs.Count == 1)
        {
            switch (pairs[0].Value)
            {
                case IDiagnosticFields record:
                    sink.Write(kind, record);

                    return;
                case JsonObject spread:
                    sink.Write(kind, (JsonObject)spread.DeepClone());

                    return;
            }
        }

        var fields = new JsonObject();
        foreach (var (name, value) in pairs)
        {
            if (name is not ("ts" or "session" or "kind"))
            {
                fields[name] = FieldValue(value);
            }
        }

        sink.Write(kind, fields);
    }

    public static JsonObject Fields<TState>(TState state)
    {
        var pairs = Pairs(state);
        if (pairs.Count == 1)
        {
            switch (pairs[0].Value)
            {
                case IDiagnosticFields record:
                    return record.ToJsonObject();
                case JsonObject spread:
                    return (JsonObject)spread.DeepClone();
            }
        }

        var fields = new JsonObject();
        foreach (var (name, value) in pairs)
        {
            fields[name] = FieldValue(value);
        }

        return fields;
    }

    public static JsonNode? FieldValue(object? value)
    {
        return value switch
        {
            null => null,
            JsonNode node => node.DeepClone(),
            bool flag => JsonValue.Create(flag),
            string text => JsonValue.Create(text),
            int number => JsonValue.Create(number),
            long number => JsonValue.Create(number),
            short number => JsonValue.Create(number),
            byte number => JsonValue.Create(number),
            sbyte number => JsonValue.Create(number),
            ushort number => JsonValue.Create(number),
            uint number => JsonValue.Create(number),
            ulong number => JsonValue.Create(number),
            double number when double.IsFinite(number) => JsonValue.Create(number),
            float number when float.IsFinite(number) => JsonValue.Create(number),
            decimal number => JsonValue.Create(number),
            DateTime time => JsonValue.Create(time.ToString("O", CultureInfo.InvariantCulture)),
            DateTimeOffset time => JsonValue.Create(time.ToString("O", CultureInfo.InvariantCulture)),
            IFormattable formattable => JsonValue.Create(formattable.ToString(null, CultureInfo.InvariantCulture)),
            _ => JsonValue.Create(value.ToString())
        };
    }

    private static List<KeyValuePair<string, object?>> Pairs<TState>(TState state)
    {
        var pairs = new List<KeyValuePair<string, object?>>();
        if (state is IEnumerable<KeyValuePair<string, object?>> values)
        {
            foreach (var pair in values)
            {
                if (pair.Key != _OriginalFormat)
                {
                    pairs.Add(pair);
                }
            }
        }

        return pairs;
    }
}
