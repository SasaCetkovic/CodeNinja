using System.Text.Json.Serialization;

namespace CodeNinja.Config;

// All profiles share this budget, so it uses TokenEstimator rather than a model-specific tokenizer.
public record CodeIntelSettings([property: JsonPropertyName("repoMapTokens")] int? RepoMapTokens = 4096);
