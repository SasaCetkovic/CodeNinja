using System.Runtime.Versioning;
using CodeNinja.Agents;
using CodeNinja.Config;

namespace CodeNinja.Tests.Agents;

/// <summary>
/// A harness child never sees the <c>HERDR_*</c> variables of the Herdr pane CodeNinja runs in, so the CLI's own Herdr
/// integration cannot report into CodeNinja's pane. The variables are process-wide, so this runs in the
/// <c>SequentialCli</c> collection, and puts them back afterwards.
/// </summary>
[UnsupportedOSPlatform("windows")]
[Collection("SequentialCli")]
public sealed class ExternalRunnerHerdrTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-runner-herdr-").FullName;
    private readonly Dictionary<string, string?> _original = HerdrSettings.PaneVariables.ToDictionary(n => n, Environment.GetEnvironmentVariable);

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
        string env = Path.Combine(_root, "env");
        string fake = Path.Combine(_root, "fake-claude");
        TestScripts.WriteExecutable(fake, $"#!/usr/bin/env bash\nenv > '{env}'\n");
        try
        {
            await ExternalRunner.RunAsync(new ExternalRunRequest("claude", fake, "task", false, _root), () => { }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CN_RUNNER_HERDR_PROBE", null);
        }

        string[] lines = File.ReadAllLines(env);
        Assert.DoesNotContain(lines, l => l.StartsWith("HERDR_", StringComparison.Ordinal));
        Assert.Contains("CN_RUNNER_HERDR_PROBE=kept", lines);
    }
}
