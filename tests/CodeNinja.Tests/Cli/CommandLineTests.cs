using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tests.Contracts;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public class CommandLineTests
{
    [Fact]
    public void Program_VersionFlag_ExitsWithZero()
    {
        var originalOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            int exitCode = Program.Main(new[] { "--version" });
            Assert.Equal(0, exitCode);
            string output = sw.ToString();
            Assert.False(string.IsNullOrWhiteSpace(output));
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    // DW-161: the run uses a fresh temp project, so it never loads this checkout's project tier or its hooks.
    [Fact]
    public void Program_NormalExecution_OnSupportedSystem_ExitsWithZero()
    {
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        string? projectRoot = null;
        try
        {
            string project = projectRoot = Directory.CreateTempSubdirectory("cn-normal-project-").FullName;
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", project);

            var result = ProgramHarness.Run(Array.Empty<string>());

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("CodeNinja initialized for repository: " + project, Lines(result.Stdout));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            DeleteBestEffort(projectRoot);
        }
    }

    // DW-154: under a developer's environment (see HermeticUserConfig.SeedDeveloperEnvironment), a ProgramHarness run
    // reads neither the user tier nor ~/.claude. The Jev hint names the run's own user settings file, whose root is
    // gone once Run returns, and both variables are the developer's again.
    [Fact]
    public void ProgramHarness_UnderDeveloperEnvironment_ReadsNoUserFiles_AndRestoresBothVariables()
    {
        const string hintPrefix = "hint: this project recommends Jev; to turn it on, set \"jev\": { \"enabled\": true } in ";
        string? originalHome = Environment.GetEnvironmentVariable("HOME");
        string? originalConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        string? devRoot = null;
        string? projectRoot = null;
        try
        {
            string dev = devRoot = Directory.CreateTempSubdirectory("cn-dev-env-").FullName;
            string project = projectRoot = Directory.CreateTempSubdirectory("cn-harness-project-").FullName;
            Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
            File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), """{"jev":{"enabled":true}}""");
            HermeticUserConfig.SeedDeveloperEnvironment(dev);
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", project);

            var result = ProgramHarness.Run(["profiles"]);

            Assert.True(result.ExitCode == 0, result.Stderr);
            Assert.Contains("GLM-5.3", result.Stdout);
            Assert.Contains("DeepSeek-V4.1-Flash", result.Stdout);
            Assert.DoesNotContain(dev, result.Stderr);
            string hint = Assert.Single(
                result.Stderr.Split('\n').Select(line => line.TrimEnd('\r')),
                line => line.StartsWith("hint:", StringComparison.Ordinal));
            Assert.StartsWith(hintPrefix, hint);
            string userSettings = hint[hintPrefix.Length..];
            Assert.EndsWith(Path.DirectorySeparatorChar + Path.Combine("codeninja", "settings.json"), userSettings);
            string configHome = Path.GetDirectoryName(Path.GetDirectoryName(userSettings))!;
            Assert.False(configHome == dev || configHome.StartsWith(dev + Path.DirectorySeparatorChar, StringComparison.Ordinal),
                $"The hint names '{userSettings}', under the developer's '{dev}'.");
            Assert.False(Directory.Exists(configHome), $"'{configHome}' still exists after Run.");
            Assert.Equal(Path.Combine(dev, "home"), Environment.GetEnvironmentVariable("HOME"));
            Assert.Equal(Path.Combine(dev, "config"), Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", originalHome);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", originalConfigHome);
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            DeleteBestEffort(devRoot);
            DeleteBestEffort(projectRoot);
        }
    }

    // DW-163: under a developer's exported XDG_STATE_HOME, a ProgramHarness run that passes no stateHome writes its
    // session under its own root, which is gone once Run returns, and leaves the developer's folder untouched.
    [Fact]
    public void ProgramHarness_UnderDeveloperStateHome_WritesNoSessionThere_AndRestoresIt()
    {
        string? originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        string? devRoot = null;
        string? projectRoot = null;
        try
        {
            string dev = devRoot = Directory.CreateTempSubdirectory("cn-dev-state-").FullName;
            string project = projectRoot = CreateMockProject();
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", dev);
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", project);
            string? seenStateHome = null;

            var result = ProgramHarness.Run(["-p", "hi"], clientFactory: _ =>
            {
                seenStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
                return AnsweringClient();
            });

            Assert.True(result.ExitCode == 0, result.Stderr);
            Assert.NotNull(seenStateHome);
            Assert.False(seenStateHome == dev || seenStateHome.StartsWith(dev + Path.DirectorySeparatorChar, StringComparison.Ordinal),
                $"Main saw XDG_STATE_HOME '{seenStateHome}', under the developer's '{dev}'.");
            Assert.False(Directory.Exists(seenStateHome), $"'{seenStateHome}' still exists after Run.");
            Assert.Empty(Directory.EnumerateFileSystemEntries(dev));
            Assert.Equal(dev, Environment.GetEnvironmentVariable("XDG_STATE_HOME"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", originalStateHome);
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            DeleteBestEffort(devRoot);
            DeleteBestEffort(projectRoot);
        }
    }

    // DW-163: a run that passes stateHome writes its session there, where it outlives the run, and an XDG_STATE_HOME
    // that was unset before the run is unset again afterwards.
    [Fact]
    public void ProgramHarness_WithStateHome_KeepsTheSessionThere_AndLeavesAnUnsetStateHomeUnset()
    {
        string? originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        string? keptRoot = null;
        string? projectRoot = null;
        try
        {
            string kept = keptRoot = Directory.CreateTempSubdirectory("cn-harness-state-").FullName;
            string project = projectRoot = CreateMockProject();
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", null);
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", project);

            var result = ProgramHarness.Run(["-p", "hi"], clientFactory: _ => AnsweringClient(), stateHome: kept);

            Assert.True(result.ExitCode == 0, result.Stderr);
            Assert.NotNull(SessionStore.FindLatest(SessionPaths.GetSessionFolder(project, kept), null));
            Assert.Null(Environment.GetEnvironmentVariable("XDG_STATE_HOME"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", originalStateHome);
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            DeleteBestEffort(keptRoot);
            DeleteBestEffort(projectRoot);
        }
    }

    // Deletes a temp directory if it was created; a failure must not mask the test's own result.
    internal static void DeleteBestEffort(string? directory)
    {
        if (directory == null)
        {
            return;
        }

        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // A fresh temp project whose default profile is a mock one; the caller deletes it.
    private static string CreateMockProject()
    {
        string project = Directory.CreateTempSubdirectory("cn-harness-project-").FullName;
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), """
            {
                "defaultProfile": "mock",
                "profiles": {
                    "mock": { "modelId": "mock-model", "provider": { "endpoint": "https://mock.example.com", "apiKey": "mock-key" } }
                }
            }
            """);
        return project;
    }

    // A scripted client that answers every request with "ok".
    private static ScriptedChatClient AnsweringClient() => new() { OnGetStreamingResponse = (_, _) => TextStream("ok") };

    private static async IAsyncEnumerable<ChatResponseUpdate> TextStream(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    // Splits captured console output into lines without their line terminators.
    private static string[] Lines(string output) =>
        output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
}
