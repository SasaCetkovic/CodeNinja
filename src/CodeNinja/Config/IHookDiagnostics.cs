namespace CodeNinja.Config;

/// <summary>
///     Sink for hook diagnostic events (e.g. hook execution and configuration loading).
///     Owned by Config as a shared interface; Session's <c>DiagnosticsLog</c> implements it.
/// </summary>
public interface IHookDiagnostics
{
    /// <summary>
    ///     Records a diagnostic event of the given kind with the given fields.
    /// </summary>
    void Write(string kind, object fields);
}