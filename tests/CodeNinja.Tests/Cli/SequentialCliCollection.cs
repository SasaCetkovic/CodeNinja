namespace CodeNinja.Tests.Cli;

/// <summary>
/// The tests that drive <c>Program.Main</c> share process-wide state: <c>Console.In</c>/<c>Out</c>/<c>Error</c>, the
/// <c>Program.*Override</c> statics, and the environment variables <c>HOME</c>, <c>XDG_CONFIG_HOME</c>,
/// <c>XDG_STATE_HOME</c>, <c>CODEX_HOME</c>, <c>CODENINJA_PROJECT_ROOT</c>, <c>VISUAL</c> and <c>EDITOR</c>. The collection runs on its own,
/// never beside another collection, so none of that leaks into other tests and no other test changes it mid-run (DW-154).
/// </summary>
[CollectionDefinition("SequentialCli", DisableParallelization = true)]
public sealed class SequentialCliCollection
{
}
