using CodeNinja.Hooks;

namespace CodeNinja.Cli;

/// <summary>
///     The hook runner seam. <see cref="Hooks.HookRunner" /> turns every failing hook process into an error result, so
///     the REPL's last-resort <c>hook</c> line for <c>SessionStart</c> (the runner itself throwing) is reached from a test
///     only with a runner that throws.
/// </summary>
public partial class Repl
{
    /// <summary>Replaces the session's hook runner (a test seam) for the lifecycle hooks the REPL runs itself.</summary>
    internal void UseHookRunner(HookRunner runner)
    {
        HookRunner = runner ?? throw new ArgumentNullException(nameof(runner));
    }
}
