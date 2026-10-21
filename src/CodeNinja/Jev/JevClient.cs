using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodeNinja.Decisions;

namespace CodeNinja.Jev;

/// <summary>
///     The Jev engine: one batched <c>POST /v1/systemone</c> per call, no retries, over <see cref="HttpClient" /> and
///     System.Text.Json. The key goes only on each request's Authorization header, never on the shared client.
/// </summary>
public sealed class JevClient : IDecisionEngine
{
    public static readonly Uri DefaultEndpoint = new("https://api.typesafe.ai/v1/systemone");
    private readonly string _apiKey;
    private readonly Uri _endpoint;

    private readonly HttpClient _http;
    private readonly TimeProvider _time;

    /// <param name="time">The clock a <c>Retry-After</c> date is measured on; <see cref="TimeProvider.System" /> by default.</param>
    public JevClient(HttpClient http, string apiKey, string model, Uri? endpoint = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        _http = http;
        _apiKey = apiKey;
        Model = model;
        _endpoint = endpoint ?? DefaultEndpoint;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The requested model id (e.g. <c>jev-latest</c>); the response names the model that answered.</summary>
    public string Model { get; }

    public async Task<DecisionResult> AskAsync(string state, IReadOnlyList<DecisionQuestion> questions, CancellationToken cancellationToken)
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

            throw new DecisionEngineException($"Jev request failed with HTTP {status}.", status, retryAfter: RetryAfter(response));
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken);

        return Parse(text, questions);
    }

    /// <summary>The response's <c>Retry-After</c>: its delay, or its date minus now (never negative); null without one.</summary>
    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;

        if (retryAfter?.Delta is { } delta)
        {
            return delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var delay = date - _time.GetUtcNow();

            return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        }

        return null;
    }

    internal static DecisionResult Parse(string text, IReadOnlyList<DecisionQuestion> questions)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new DecisionEngineException("Jev response is not valid JSON.", inner: ex);
        }

        using (doc)
        {
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new DecisionEngineException("Jev response is not a JSON object.");
            }

            if (!root.TryGetProperty("model", out var modelElement) ||
                modelElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(modelElement.GetString()))
            {
                throw new DecisionEngineException("Jev response has no model id.");
            }

            if (!root.TryGetProperty("answers", out var answersElement) || answersElement.ValueKind != JsonValueKind.Object)
            {
                throw new DecisionEngineException("Jev response has no answers object.");
            }

            var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
            foreach (var question in questions)
            {
                if (!answersElement.TryGetProperty(question.Id, out var answerElement) ||
                    answerElement.ValueKind != JsonValueKind.Object)
                {
                    throw new DecisionEngineException($"Jev response has no answer for question '{question.Id}'.");
                }

                answers[question.Id] = ParseAnswer(question, answerElement);
            }

            return new DecisionResult(modelElement.GetString()!, answers, answersElement.Clone());
        }
    }

    private static DecisionAnswer ParseAnswer(DecisionQuestion question, JsonElement element)
    {
        var type = element.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString()
            : null;

        if (!string.Equals(type, question.Type, StringComparison.Ordinal))
        {
            throw new DecisionEngineException($"Jev answer '{question.Id}' has type '{type}', expected '{question.Type}'.");
        }

        var confidence = OptionalNumber(element, "confidence", question.Id);
        var probabilities = OptionalNumberMap(element, "probabilities", question.Id);

        switch (question)
        {
            case NoulQuestion:
                return new DecisionAnswer(
                    type!,
                    RequiredNumber(element, "noul", question.Id),
                    Confidence: confidence,
                    Probabilities: probabilities);

            case ChoiceQuestion choiceQuestion:
                if (!element.TryGetProperty("choice", out var choiceElement) ||
                    choiceElement.ValueKind != JsonValueKind.String ||
                    !choiceQuestion.Options.ContainsKey(choiceElement.GetString()!))
                {
                    throw new DecisionEngineException($"Jev answer '{question.Id}' has no valid choice.");
                }

                return new DecisionAnswer(
                    type!,
                    Choice: choiceElement.GetString(),
                    Confidence: confidence,
                    Probabilities: probabilities);

            case ScoreQuestion:
                return new DecisionAnswer(
                    type!,
                    Score: RequiredNumber(element, "score", question.Id),
                    Confidence: confidence,
                    Probabilities: probabilities,
                    Legend: OptionalStringMap(element, "legend", question.Id));

            default:
                throw new DecisionEngineException($"Unsupported Jev question type '{question.Type}'.");
        }
    }

    private static double RequiredNumber(JsonElement element, string name, string id)
    {
        return OptionalNumber(element, name, id) ?? throw new DecisionEngineException($"Jev answer '{id}' has no '{name}'.");
    }

    private static double? OptionalNumber(JsonElement element, string name, string id)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number))
        {
            throw new DecisionEngineException($"Jev answer '{id}' has a non-numeric '{name}'.");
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
            throw new DecisionEngineException($"Jev answer '{id}' has a malformed '{name}'.");
        }

        var map = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetDouble(out var number))
            {
                throw new DecisionEngineException($"Jev answer '{id}' has a malformed '{name}'.");
            }

            map[property.Name] = number;
        }

        return map;
    }

    /// <summary>
    ///     A map of strings, such as a score's <c>legend</c>; a value that is not a string (an object, an array, a number) is
    ///     kept as its raw JSON text.
    /// </summary>
    private static IReadOnlyDictionary<string, string>? OptionalStringMap(JsonElement element, string name, string id)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new DecisionEngineException($"Jev answer '{id}' has a malformed '{name}'.");
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            map[property.Name] = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()!
                : property.Value.GetRawText();
        }

        return map;
    }
}
