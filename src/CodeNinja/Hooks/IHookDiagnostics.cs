namespace CodeNinja.Hooks;

/// <summary>
/// Sink for hook diagnostic events (one <c>hook</c> event per executed command). Owned by Hooks so the
/// runner does not depend on Session; Session's <c>DiagnosticsLog</c> implements it.
/// </summary>
public interface IHookDiagnostics
{
    /// <summary>
    /// Records a diagnostic event of the given kind with the given fields.
    /// </summary>
    void Write(string kind, object fields);
}
