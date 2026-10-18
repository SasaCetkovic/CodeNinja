using CodeNinja.Config;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests;

/// <summary>
/// Loggers over a test's diagnostics sink, as the product builds them (<see cref="DiagnosticsLogging.CreateFactory"/>,
/// without forwarding): the code under test logs its events, and the sink receives them as the session log would.
/// </summary>
internal static class SinkLoggers
{
    public static ILogger<T> LoggerFor<T>(this IDiagnosticsSink sink) => DiagnosticsLogging.CreateFactory(sink, null).CreateLogger<T>();

    public static ILogger LoggerFor(this IDiagnosticsSink sink, Type category) => DiagnosticsLogging.CreateFactory(sink, null).CreateLogger(category);
}
