using CodeNinja.Config;
using CodeNinja.Hooks;

namespace CodeNinja.Tests.Hooks;

/// <summary>
/// A hook command never sees the <c>HERDR_*</c> variables of the Herdr pane CodeNinja runs in, so a hook's own Herdr
/// integration (Claude's <c>herdr-agent-state.sh</c>) cannot register an agent in CodeNinja's pane. The variables are
/// process-wide, so this runs in the <c>SequentialCli</c> collection, and puts them back afterwards.
/// </summary>
[Collection("SequentialCli")]
public sealed class HookProcessHerdrTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-hook-herdr-").FullName;
    private readonly Dictionary<string, string?> _original = HerdrSettings.PaneVariables.Append("CN_HOOK_HERDR_PROBE")
        .ToDictionary(n => n, Environment.GetEnvironmentVariable);

    public void Dispose()
    {
        foreach (var (name, value) in _original) Environment.SetEnvironmentVariable(name, value);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task TheHooksEnvironment_HasNoHerdrVariable_AndKeepsTheOthers()
    {
        foreach (var name in HerdrSettings.PaneVariables) Environment.SetEnvironmentVariable(name, "set-" + name);
        Environment.SetEnvironmentVariable("CN_HOOK_HERDR_PROBE", "kept");

        // Report only matching names and the synthetic probe, never the environment.
        const string probe = """
            printf '%s\n' "${!HERDR_@}" "CN_HOOK_HERDR_PROBE=$CN_HOOK_HERDR_PROBE"
            """;
        var output = await new DefaultHookProcessExecutor().ExecuteAsync(probe, _root, string.Empty, 10);

        Assert.Equal(0, output.ExitCode);
        Assert.Equal("CN_HOOK_HERDR_PROBE=kept\n", output.Stdout);
    }
}
