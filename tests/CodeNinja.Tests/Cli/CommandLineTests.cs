using CodeNinja.Tests.Contracts;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// User settings seeding through <see cref="ProgramHarness"/>: the first run that loads settings writes the default user
/// settings file, and the commands that load none write nothing.
/// </summary>
[Collection("SequentialCli")]
public class CommandLineTests
{
    // A settings-loading run (a session or a profile listing) seeds the user settings file at the hermetic path before
    // loading it, without a warning; `prompt list`, `--version` and `--help` load no settings, so they seed nothing. The
    // run passes userRoot so the file outlives it.
    [Theory]
    [InlineData(true, "profiles", "list")]
    [InlineData(true, "-p", "hello")]
    [InlineData(false, "prompt", "list")]
    [InlineData(false, "--version")]
    [InlineData(false, "--help")]
    public async Task FirstRun_SeedsTheUserSettingsFile_OnlyWhenItLoadsSettings(bool seeds, params string[] args)
    {
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        string? userRoot = null;
        string? projectRoot = null;
        try
        {
            string root = userRoot = Directory.CreateTempSubdirectory("cn-seed-user-").FullName;
            string project = projectRoot = CreateMockProject();
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", project);
            string userSettings = Path.Combine(root, "config", "codeninja", "settings.json");

            var result = await ProgramHarness.RunAsync(args, clientFactory: _ => AnsweringClient(), userRoot: root);

            Assert.True(result.ExitCode == 0, result.Stderr);
            Assert.Equal(seeds, File.Exists(userSettings));
            Assert.DoesNotContain("warning:", result.Stderr);
            if (seeds)
            {
                // A second run loads the seeded file as it is.
                Assert.True((await ProgramHarness.RunAsync(["profiles"], userRoot: root)).ExitCode == 0);
            }
        }
        finally
        {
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
        string project = Directory.CreateTempSubdirectory("cn-seed-project-").FullName;
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), """
            {
                "defaultProfile": "mock",
                "providers": {
                    "mock": {"endpoint": "https://mock.example.com", "apiKey": "mock-key"}
                },
                "profiles": [
                    {"name": "mock", "type": "main", "provider": "mock", "model": "mock-model"}
                ]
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
}
