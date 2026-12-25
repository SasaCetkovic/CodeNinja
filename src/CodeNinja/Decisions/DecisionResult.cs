using System.Text.Json;

namespace CodeNinja.Decisions;

public sealed record DecisionAnswer(
    string Type,
    double? Noul = null,
    string? Choice = null,
    double? Score = null,
    double? Confidence = null,
    IReadOnlyDictionary<string, double>? Probabilities = null,
    IReadOnlyDictionary<string, string>? Legend = null);

// Diagnostics need the original answers, including fields the parser ignores.
public sealed record DecisionResult(string Model, IReadOnlyDictionary<string, DecisionAnswer> Answers, JsonElement RawAnswers);
