using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Code intelligence and repository map configuration. <c>codeIntel.repoMapTokens</c> is the repository map
///     (directory-grouped file tree) budget in tokens by <see cref="TokenEstimator" /> (one per four UTF-8 bytes,
///     rounded up; not the model's tokenizer), default 4096: the map, heading and any omission footer included, never
///     exceeds it. <c>0</c> or less turns the map off. It is one global setting that applies to every profile; profiles
///     have no budget of their own.
/// </summary>
public record CodeIntelSettings([property: JsonPropertyName("repoMapTokens")] int? RepoMapTokens = 4096);
