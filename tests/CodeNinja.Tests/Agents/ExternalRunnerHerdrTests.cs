using CodeNinja.Agents;
using CodeNinja.Config;

namespace CodeNinja.Tests.Agents;

/// <summary>
/// A harness child never sees the <c>HERDR_*</c> variables of the Herdr pane CodeNinja runs in, so the CLI's own Herdr
/// integration cannot report into CodeNinja's pane. The variables are process-wide, so this runs in the
/// <c>SequentialCli</c> collection, and puts them back afterwards.
/// </summary>
[Collection("SequentialCli")]
public sealed class ExternalRunnerHerdrTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-runner-herdr-").FullName;
    private readonly Dictionary<string, string?> _original = HerdrSettings.PaneVariables.Append("CN_RUNNER_HERDR_PROBE")
        .ToDictionary(n => n, Environment.GetEnvironmentVariable);

    public void Dispose()
    {
        foreach (var (name, value) in _original) Environment.SetEnvironmentVariable(name, value);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task TheChildsEnvironment_HasNoHerdrVariable_AndKeepsTheOthers()
    {
        foreach (var name in HerdrSettings.PaneVariables) Environment.SetEnvironmentVariable(name, "set-" + name);
        Environment.SetEnvironmentVariable("CN_RUNNER_HERDR_PROBE", "kept");
        // Report only matching names and the synthetic probe, never the environment.
        string fake = TestScripts.WriteExecutable(Path.Combine(_root, "fake-claude"), """
            #!/usr/bin/env bash
            printf '%s\n' "${!HERDR_@}" "CN_RUNNER_HERDR_PROBE=$CN_RUNNER_HERDR_PROBE" > probe
            """);
        await ExternalRunner.RunAsync(new ExternalRunRequest("claude", fake, "task", false, _root), () => { }, CancellationToken.None);

        Assert.Equal(["CN_RUNNER_HERDR_PROBE=kept"], File.ReadAllLines(Path.Combine(_root, "probe")));
    }
}
