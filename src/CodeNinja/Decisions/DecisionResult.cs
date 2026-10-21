using System.Text.Json;

namespace CodeNinja.Decisions;

/// <summary>
///     One parsed answer. Which value fields are set depends on <see cref="Type" />; a <c>noul</c> has no confidence.
/// </summary>
public sealed record DecisionAnswer(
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
public sealed record DecisionResult(string Model, IReadOnlyDictionary<string, DecisionAnswer> Answers, JsonElement RawAnswers);
