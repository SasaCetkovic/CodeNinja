using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Jev;

/// <summary>
///     The single Jev client: one batched <c>POST /v1/systemone</c> per call, no retries.
/// </summary>
public interface IJevClient
{
    /// <summary>
    ///     Sends all <paramref name="questions" /> in one request. Throws <see cref="JevException" /> on a non-2xx status,
    ///     an unparseable body or a missing/mistyped answer; cancellation surfaces as <see cref="OperationCanceledException" />.
    /// </summary>
    Task<JevResult> AskAsync(string state, IReadOnlyList<JevQuestion> questions, CancellationToken cancellationToken);
}

/// <summary>
///     One parsed answer. Which value fields are set depends on <see cref="Type" />; a <c>noul</c> has no confidence.
/// </summary>
public sealed record JevAnswer(
    string Type,
    double? Noul = null,
    string? Choice = null,
    double? Score = null,
    double? Confidence = null,
    IReadOnlyDictionary<string, double>? Probabilities = null,
    IReadOnlyDictionary<string, string>? Legend = null);

/// <summary>
///     The responding model id, the parsed answers by question id, and the raw <c>answers</c> object for logging.
/// </summary>
public sealed record JevResult(string Model, IReadOnlyDictionary<string, JevAnswer> Answers, JsonElement RawAnswers);

/// <summary>
///     A failed Jev call. <see cref="StatusCode" /> is set for a non-2xx response and null for a malformed one.
///     Messages never carry the API key.
/// </summary>
public class JevException : Exception
{
    public JevException(string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int? StatusCode { get; }
}

/// <summary>
///     <see cref="HttpClient" /> + System.Text.Json implementation of <see cref="IJevClient" />.
///     The key goes only on each request's Authorization header, never on the shared client.
/// </summary>
public sealed class JevClient : IJevClient
{
    public static readonly Uri DefaultEndpoint = new("https://api.typesafe.ai/v1/systemone");
    private readonly string _apiKey;
    private readonly Uri _endpoint;

    private readonly HttpClient _http;

    public JevClient(HttpClient http, string apiKey, string model, Uri? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        _http = http;
        _apiKey = apiKey;
        Model = model;
        _endpoint = endpoint ?? DefaultEndpoint;
    }

    /// <summary>The requested model id (e.g. <c>jev-latest</c>); the response names the model that answered.</summary>
    public string Model { get; }

    public async Task<JevResult> AskAsync(string state, IReadOnlyList<JevQuestion> questions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(questions);

        var body = JevWire.Body(Model, state, questions);
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;

            throw new JevException($"Jev request failed with HTTP {status}.", status);
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken);

        return Parse(text, questions);
    }

    internal static JevResult Parse(string text, IReadOnlyList<JevQuestion> questions)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new JevException("Jev response is not valid JSON.", inner: ex);
        }

        using (doc)
        {
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JevException("Jev response is not a JSON object.");
            }

            if (!root.TryGetProperty("model", out var modelElement) ||
                modelElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(modelElement.GetString()))
            {
                throw new JevException("Jev response has no model id.");
            }

            if (!root.TryGetProperty("answers", out var answersElement) || answersElement.ValueKind != JsonValueKind.Object)
            {
                throw new JevException("Jev response has no answers object.");
            }

            var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal);
            foreach (var question in questions)
            {
                if (!answersElement.TryGetProperty(question.Id, out var answerElement) ||
                    answerElement.ValueKind != JsonValueKind.Object)
                {
                    throw new JevException($"Jev response has no answer for question '{question.Id}'.");
                }

                answers[question.Id] = ParseAnswer(question, answerElement);
            }

            return new JevResult(modelElement.GetString()!, answers, answersElement.Clone());
        }
    }

    private static JevAnswer ParseAnswer(JevQuestion question, JsonElement element)
    {
        var type = element.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString()
            : null;

        if (!string.Equals(type, question.Type, StringComparison.Ordinal))
        {
            throw new JevException($"Jev answer '{question.Id}' has type '{type}', expected '{question.Type}'.");
        }

        var confidence = OptionalNumber(element, "confidence", question.Id);
        var probabilities = OptionalNumberMap(element, "probabilities", question.Id);

        switch (question)
        {
            case NoulQuestion:
                return new JevAnswer(
                    type!,
                    RequiredNumber(element, "noul", question.Id),
                    Confidence: confidence,
                    Probabilities: probabilities);

            case ChoiceQuestion choiceQuestion:
                if (!element.TryGetProperty("choice", out var choiceElement) ||
                    choiceElement.ValueKind != JsonValueKind.String ||
                    !choiceQuestion.Options.ContainsKey(choiceElement.GetString()!))
                {
                    throw new JevException($"Jev answer '{question.Id}' has no valid choice.");
                }

                return new JevAnswer(
                    type!,
                    Choice: choiceElement.GetString(),
                    Confidence: confidence,
                    Probabilities: probabilities);

            case ScoreQuestion:
                return new JevAnswer(
                    type!,
                    Score: RequiredNumber(element, "score", question.Id),
                    Confidence: confidence,
                    Probabilities: probabilities,
                    Legend: OptionalStringMap(element, "legend", question.Id));

            default:
                throw new JevException($"Unsupported Jev question type '{question.Type}'.");
        }
    }

    private static double RequiredNumber(JsonElement element, string name, string id)
    {
        return OptionalNumber(element, name, id) ?? throw new JevException($"Jev answer '{id}' has no '{name}'.");
    }

    private static double? OptionalNumber(JsonElement element, string name, string id)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number))
        {
            throw new JevException($"Jev answer '{id}' has a non-numeric '{name}'.");
        }

        return number;
    }

    private static IReadOnlyDictionary<string, double>? OptionalNumberMap(JsonElement element, string name, string id)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new JevException($"Jev answer '{id}' has a malformed '{name}'.");
        }

        var map = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetDouble(out var number))
            {
                throw new JevException($"Jev answer '{id}' has a malformed '{name}'.");
            }

            map[property.Name] = number;
        }

        return map;
    }

    private static IReadOnlyDictionary<string, string>? OptionalStringMap(JsonElement element, string name, string id)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new JevException($"Jev answer '{id}' has a malformed '{name}'.");
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                throw new JevException($"Jev answer '{id}' has a malformed '{name}'.");
            }

            map[property.Name] = property.Value.GetString()!;
        }

        return map;
    }
}
