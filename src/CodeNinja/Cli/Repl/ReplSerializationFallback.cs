using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Utilities;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     The <c>serialization-fallback</c> diagnostics line: a free-form value of a type no metadata covers is written as
///     its text (reflection-based serialization is off, <c>docs/native-aot.md</c>), so a turn never breaks on it, but the
///     REPL's (root) session log records the type, once per type per log file (the log context keeps each
///     <see cref="IOncePerLogFields" /> record once), also for a fallback inside a child. Only this Repl's own flow is
///     observed, so Repls that run side by side never write into each other's logs.
/// </summary>
public partial class Repl
{
    /// <summary>Observes the text fallbacks of the calling flow until disposed; each entry point opens one.</summary>
    private IDisposable ObserveSerializationFallbacks()
    {
        return JsonFreeForm.ObserveTextFallbacks(WriteSerializationFallback);
    }

    private void WriteSerializationFallback(Type type)
    {
        var name = type.FullName ?? type.Name;

        // The REPL's own log, also when a child's scope is the innermost one.
        using var logScope = _logger.BeginScope(_logContext);
        _logger.SerializationFallback(new SerializationFallbackFields(name));
    }

    /// <summary>The <c>serialization-fallback</c> record: the type's name, written once per log.</summary>
    private sealed record SerializationFallbackFields(string Type) : IOncePerLogFields
    {
        string IOncePerLogFields.OncePerLogKey => Type;

        public JsonObject ToJsonObject()
        {
            return new JsonObject { ["type"] = Type };
        }
    }
}
