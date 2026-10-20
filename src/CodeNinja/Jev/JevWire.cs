using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Jev;

/// <summary>
///     The single wire serialization shared by the client (request body) and <see cref="JevLimits" /> (byte budget).
///     Questions are measured as their serialized wire member; the state is measured as its raw UTF-8 text, because Jev's
///     token limit applies to the decoded text, not its JSON escapes. Relaxed escaping keeps non-ASCII text at its UTF-8 size.
/// </summary>
internal static class JevWire
{
    internal static readonly JsonSerializerOptions Options = JsonText.Relaxed;

    /// <summary>The wire options with <paramref name="resolver" />'s metadata, for a decision point's own state records.</summary>
    internal static JsonSerializerOptions OptionsWith(IJsonTypeInfoResolver resolver)
    {
        return JsonText.RelaxedWith(resolver);
    }

    /// <summary>The serialized <c>"id":{...}</c> member of one question.</summary>
    internal static string QuestionMember(JevQuestion question)
    {
        return JsonText.Quote(question.Id) + ":" + question.ToWire().ToJsonString(Options);
    }

    internal static string Body(string model, string state, IReadOnlyList<JevQuestion> questions)
    {
        var questionsNode = new JsonObject();
        foreach (var question in questions)
        {
            if (questionsNode.ContainsKey(question.Id))
            {
                throw new ArgumentException($"Duplicate Jev question id '{question.Id}'.", nameof(questions));
            }

            questionsNode[question.Id] = question.ToWire();
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["state"] = state,
            ["questions"] = questionsNode
        };

        return body.ToJsonString(Options);
    }
}