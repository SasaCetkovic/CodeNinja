using CodeNinja.Hooks;

namespace CodeNinja.Cli;

public partial class Repl
{
    // HookRunner converts process failures to error results, so testing SessionStart's exception
    // handler requires a runner that throws.
    internal void UseHookRunner(HookRunner runner)
    {
        HookRunner = runner ?? throw new ArgumentNullException(nameof(runner));
    }
}
