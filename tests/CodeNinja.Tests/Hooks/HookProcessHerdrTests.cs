using System.Runtime.Versioning;
using CodeNinja.Config;
using CodeNinja.Hooks;

namespace CodeNinja.Tests.Hooks;

/// <summary>
/// A hook command never sees the <c>HERDR_*</c> variables of the Herdr pane CodeNinja runs in, so a hook's own Herdr
/// integration (Claude's <c>herdr-agent-state.sh</c>) cannot register an agent in CodeNinja's pane. The variables are
/// process-wide, so this runs in the <c>SequentialCli</c> collection, and puts them back afterwards.
/// </summary>
[UnsupportedOSPlatform("windows")]
[Collection("SequentialCli")]
public sealed class HookProcessHerdrTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-hook-herdr-").FullName;
    private readonly Dictionary<string, string?> _original = HerdrSettings.PaneVariables.ToDictionary(n => n, Environment.GetEnvironmentVariable);

    public void Dispose()
    {
        foreach (var (name, value) in _original) Environment.SetEnvironmentVariable(name, value);
        Environment.SetEnvironmentVariable("CN_HOOK_HERDR_PROBE", null);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task TheHooksEnvironment_HasNoHerdrVariable_AndKeepsTheOthers()
    {
        foreach (var name in HerdrSettings.PaneVariables) Environment.SetEnvironmentVariable(name, "set-" + name);
        Environment.SetEnvironmentVariable("CN_HOOK_HERDR_PROBE", "kept");

        var output = await new DefaultHookProcessExecutor().ExecuteAsync("env", _root, string.Empty, 10);

        Assert.Equal(0, output.ExitCode);
        string[] lines = output.Stdout.Split('\n');
        Assert.DoesNotContain(lines, l => l.StartsWith("HERDR_", StringComparison.Ordinal));
        Assert.Contains("CN_HOOK_HERDR_PROBE=kept", lines);
    }
}
