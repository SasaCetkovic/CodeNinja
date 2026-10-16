using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Search configuration. <c>SensitiveFiles</c> (<c>search.sensitiveFiles</c>) adds patterns to the built-in
///     sensitive-file denylist (<see cref="Config.SensitiveFiles" />); layers merge by union, so patterns only accumulate.
/// </summary>
public record SearchSettings([property: JsonPropertyName("respectIgnore")] bool? RespectIgnore = false, [property: JsonPropertyName("sensitiveFiles")] IReadOnlyList<string>? SensitiveFiles = null);
