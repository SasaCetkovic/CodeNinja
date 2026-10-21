using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Decisions;

/// <summary>
///     The one JSON form of decision requests, shared by the state filters, <see cref="DecisionLimits" /> (byte budget) and
///     the engines. Relaxed escaping keeps non-ASCII text at its UTF-8 size.
/// </summary>
internal static class DecisionJson
{
    internal static readonly JsonSerializerOptions Options = JsonText.Relaxed;

    /// <summary>The request options with <paramref name="resolver" />'s metadata, for a decision point's own state records.</summary>
    internal static JsonSerializerOptions OptionsWith(IJsonTypeInfoResolver resolver)
    {
        return JsonText.RelaxedWith(resolver);
    }

    /// <summary>The serialized <c>"id":{...}</c> member of one question.</summary>
    internal static string QuestionMember(DecisionQuestion question)
    {
        return JsonText.Quote(question.Id) + ":" + question.ToJson().ToJsonString(Options);
    }
}
