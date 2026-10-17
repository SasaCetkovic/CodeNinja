using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Utilities;

namespace CodeNinja.Cli;

/// <summary>
///     The <c>serialization-fallback</c> diagnostics line: a free-form value of a type no metadata covers is written as
///     its text (reflection-based serialization is off, <c>docs/native-aot.md</c>), so a turn never breaks on it, but the
///     session log records the type, once per type per log. Only this Repl's own flow is observed, so Repls that run side
///     by side never write into each other's logs.
/// </summary>
public partial class Repl
{
    // Types already recorded, per session log (by file path: each bind makes a new DiagnosticsLog for the same file).
    private readonly Dictionary<string, HashSet<string>> _fallbackTypesByLog = new(ProjectPaths.Comparer);
    private readonly Lock _fallbackLock = new();

    /// <summary>Observes the text fallbacks of the calling flow until disposed; each entry point opens one.</summary>
    private IDisposable ObserveSerializationFallbacks()
    {
        return JsonFreeForm.ObserveTextFallbacks(WriteSerializationFallback);
    }

    private void WriteSerializationFallback(Type type)
    {
        var diagnostics = _diagnostics;
        if (diagnostics is null)
        {
            return;
        }

        var name = type.FullName ?? type.Name;
        lock (_fallbackLock)
        {
            if (!_fallbackTypesByLog.TryGetValue(diagnostics.FilePath, out var types))
            {
                _fallbackTypesByLog[diagnostics.FilePath] = types = new HashSet<string>(StringComparer.Ordinal);
            }

            if (!types.Add(name))
            {
                return;
            }
        }

        diagnostics.Write("serialization-fallback", new JsonObject { ["type"] = name });
    }
}
