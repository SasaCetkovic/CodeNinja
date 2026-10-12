using CodeNinja.Cli;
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
    public async Task Program_VersionFlag_ExitsWithZero()
    {
        var originalOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            int exitCode = await Program.Main(new[] { "--version" });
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
    public async Task Program_NormalExecution_OnSupportedSystem_ExitsWithZero()
    {
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        string? projectRoot = null;
        try
        {
            string project = projectRoot = Directory.CreateTempSubdirectory("cn-normal-project-").FullName;
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", project);

            var result = await ProgramHarness.RunAsync(Array.Empty<string>());

            Assert.Equal(0, result.ExitCode);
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
    public async Task ProgramHarness_UnderDeveloperEnvironment_ReadsNoUserFiles_AndRestoresBothVariables()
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

            var result = await ProgramHarness.RunAsync(["profiles"]);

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
    public async Task ProgramHarness_UnderDeveloperStateHome_WritesNoSessionThere_AndRestoresIt()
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

            var result = await ProgramHarness.RunAsync(["-p", "hi"], clientFactory: _ =>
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
    public async Task ProgramHarness_WithStateHome_KeepsTheSessionThere_AndLeavesAnUnsetStateHomeUnset()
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

            var result = await ProgramHarness.RunAsync(["-p", "hi"], clientFactory: _ => AnsweringClient(), stateHome: kept);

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

    // A settings-loading run (here `profiles list`) seeds the user settings file at the hermetic path before loading;
    // the run passes userRoot so the file outlives it. The file is the default content and the run prints no warning.
    [Fact]
    public async Task ProfilesList_WithNoUserSettingsFile_SeedsTheDefaultOne()
    {
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        string? userRoot = null;
        string? projectRoot = null;
        try
        {
            string root = userRoot = Directory.CreateTempSubdirectory("cn-seed-user-").FullName;
            string project = projectRoot = Directory.CreateTempSubdirectory("cn-seed-project-").FullName;
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", project);
            using var fixture = new HermeticUserConfig(root);
            Assert.False(File.Exists(fixture.UserSettingsPath));

            var result = await ProgramHarness.RunAsync(["profiles", "list"], userRoot: root);

            Assert.True(result.ExitCode == 0, result.Stderr);
            Assert.DoesNotContain("warning: cannot write user settings file", result.Stderr);
            Assert.True(File.Exists(fixture.UserSettingsPath));
            Assert.Equal(UserSettingsFile.DefaultContent(), File.ReadAllText(fixture.UserSettingsPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            DeleteBestEffort(userRoot);
            DeleteBestEffort(projectRoot);
        }
    }

    // The root action (sessions and `-p` one-shot runs) seeds the user settings file before loading settings; the
    // onExecute stub keeps the run from reaching a model.
    [Fact]
    public async Task OneShot_WithNoUserSettingsFile_SeedsTheDefaultOne()
    {
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        var originalErr = Console.Error;
        string? userRoot = null;
        string? projectRoot = null;
        try
        {
            string root = userRoot = Directory.CreateTempSubdirectory("cn-seed-user-").FullName;
            string project = projectRoot = Directory.CreateTempSubdirectory("cn-seed-project-").FullName;
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", project);
            using var fixture = new HermeticUserConfig(root);
            using var stderr = new StringWriter();
            Console.SetError(stderr);
            var rootCommand = CommandLineBuilder.BuildRootCommand((_, _) => Task.FromResult(0));

            int exitCode = await rootCommand.Parse(["-p", "hello"]).InvokeAsync();

            Assert.Equal(0, exitCode);
            Assert.DoesNotContain("warning: cannot write user settings file", stderr.ToString());
            Assert.True(File.Exists(fixture.UserSettingsPath));
            Assert.Equal(UserSettingsFile.DefaultContent(), File.ReadAllText(fixture.UserSettingsPath));
        }
        finally
        {
            Console.SetError(originalErr);
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            DeleteBestEffort(userRoot);
            DeleteBestEffort(projectRoot);
        }
    }

    // `prompt list`, `--version` and `--help` load no settings, so they seed no user settings file.
    [Fact]
    public async Task PromptListAndVersion_WithNoUserSettingsFile_SeedNothing()
    {
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        var originalOut = Console.Out;
        string? userRoot = null;
        string? projectRoot = null;
        try
        {
            string root = userRoot = Directory.CreateTempSubdirectory("cn-noseed-user-").FullName;
            string project = projectRoot = Directory.CreateTempSubdirectory("cn-noseed-project-").FullName;
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", project);
            using var fixture = new HermeticUserConfig(root);

            var list = await ProgramHarness.RunAsync(["prompt", "list"], userRoot: root);
            Assert.True(list.ExitCode == 0, list.Stderr);
            Assert.False(File.Exists(fixture.UserSettingsPath));

            using var sw = new StringWriter();
            Console.SetOut(sw);
            Assert.Equal(0, await Program.Main(["--version"]));
            Assert.False(File.Exists(fixture.UserSettingsPath));
            Assert.Equal(0, await Program.Main(["--help"]));
            Assert.False(File.Exists(fixture.UserSettingsPath));
        }
        finally
        {
            Console.SetOut(originalOut);
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            DeleteBestEffort(userRoot);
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

    [Theory]
    [InlineData(new[] { "login" }, true)]
    [InlineData(new[] { "login", "chatgpt" }, true)]
    [InlineData(new[] { "login", "chatgpt", "--device" }, true)]
    [InlineData(new[] { "login", "status" }, true)]
    [InlineData(new[] { "logout" }, true)]
    [InlineData(new[] { "logout", "chatgpt" }, true)]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "-p", "login" }, false)]
    [InlineData(new[] { "--resume" }, false)]
    [InlineData(new[] { "profiles" }, false)]
    [InlineData(new[] { "profiles", "list" }, false)]
    [InlineData(new[] { "prompt", "list" }, false)]
    [InlineData(new[] { "prompt", "show", "default" }, false)]
    [InlineData(new[] { "mcp" }, false)]
    [InlineData(new[] { "mcp", "list" }, false)]
    [InlineData(new[] { "mcp", "remove", "x" }, false)]
    public void OnlyLoginAndLogout_KeepSystemCommandLinesProcessTerminationHandler(string[] args, bool handlerOn)
    {
        // Login's Ctrl+C reaches it only through the handler; elsewhere the handler would turn a session's Ctrl+C into a
        // cancellation of the whole action.
        var root = CommandLineBuilder.BuildRootCommand((_, _) => Task.FromResult(0));

        var configuration = CommandLineBuilder.InvocationConfigurationFor(root.Parse(args));

        if (handlerOn) Assert.NotNull(configuration.ProcessTerminationTimeout);
        else Assert.Null(configuration.ProcessTerminationTimeout);
    }

    // Splits captured console output into lines without their line terminators.
    private static string[] Lines(string output) =>
        output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
}
