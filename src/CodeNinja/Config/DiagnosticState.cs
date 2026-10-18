using System.Globalization;
using System.Text.Json.Nodes;

namespace CodeNinja.Config;

/// <summary>
///     How a log entry's state becomes diagnostics fields, the one mapping every log destination shares: the state's
///     pairs, in their order, are the fields, the generator's <c>{OriginalFormat}</c> left out. One
///     <see cref="IDiagnosticFields" /> value is that record, and one <see cref="JsonObject" /> value is those fields. A
///     value is written as JSON null, a boolean, a string or a number, a <see cref="JsonNode" /> as a copy, a
///     <see cref="DateTime" /> or <see cref="DateTimeOffset" /> in the round-trip (ISO-8601) format, and anything else as
///     its invariant-culture text.
/// </summary>
public static class DiagnosticState
{
    private const string _OriginalFormat = "{OriginalFormat}";

    /// <summary>
    ///     Writes <paramref name="state" /> to <paramref name="sink" /> as one <paramref name="kind" /> line: a single record
    ///     as that record, so the sink sees its type, a single <see cref="JsonObject" /> as those fields, and any other
    ///     pairs as fields without the envelope's <c>ts</c>, <c>session</c> and <c>kind</c>.
    /// </summary>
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

    /// <summary>
    ///     <paramref name="state" />'s pairs as one object of fields, every name kept: a single record or
    ///     <see cref="JsonObject" /> expanded into its fields.
    /// </summary>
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

    /// <summary>A state value as a diagnostics field value.</summary>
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

    /// <summary>The state's pairs without <c>{OriginalFormat}</c>; none for a state that is no list of pairs.</summary>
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
