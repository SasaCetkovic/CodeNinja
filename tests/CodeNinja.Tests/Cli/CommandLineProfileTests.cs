using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Profiles at the CLI surface, through <see cref="ProgramHarness"/>: the listing of every tier with its secrets
/// redacted, settings errors, an unset <c>${VAR}</c>, and case-insensitive profile names (DW-160, DW-177, DW-192). Each
/// run uses a fresh temp project and user root under this test's root.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineProfileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-cli-profile-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    private string Project => Path.Combine(_root, "project");
    private string UserRoot => Path.Combine(_root, "user");
    private string ProjectSettings => Path.Combine(Project, ".codeninja", "settings.json");

    public CommandLineProfileTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        CommandLineTests.DeleteBestEffort(_root);
    }

    // Runs Main with args in the project whose .codeninja/settings.json is settingsJson; a model request fails the run.
    private async Task<ProgramHarness.Result> RunInProjectAsync(string settingsJson, string[] args)
    {
        File.WriteAllText(ProjectSettings, settingsJson);
        return await ProgramHarness.RunAsync(args, clientFactory: _ => throw new InvalidOperationException("no network in test"),
            userRoot: UserRoot);
    }

    // Splits captured console output into lines without their line terminators.
    private static string[] Lines(string output) =>
        output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

    // The lines of the listing block of the profile whose header line is header, up to the next profile's header.
    private static string[] ProfileBlock(string output, string header)
    {
        string[] lines = Lines(output);
        int start = Array.IndexOf(lines, header);
        Assert.True(start >= 0, $"No listing block with header '{header}'");
        int end = start + 1;
        while (end < lines.Length && !lines[end].StartsWith("  - ", StringComparison.Ordinal))
        {
            end++;
        }
        return lines[start..end];
    }

    // The listing merges the built-in profiles with the user tier (read from the run's XDG_CONFIG_HOME, DW-154) and the
    // project tier (the temp project, never this checkout's, DW-161).
    [Theory]
    [InlineData("profiles")]
    [InlineData("profiles", "list")]
    [InlineData("--list-profiles")]
    public async Task Listing_ShowsBuiltInUserAndProjectProfiles_AndExits0(params string[] args)
    {
        string userSettings = Path.Combine(UserRoot, "config", "codeninja", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(userSettings)!);
        File.WriteAllText(userSettings, """{ "profiles": { "user-tier-only": { "modelId": "user-tier-model" } } }""");

        var result = await RunInProjectAsync("""{ "profiles": { "project-only": { "modelId": "project-model" } } }""", args);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("GLM-5.3", result.Stdout);
        Assert.Contains("DeepSeek-V4.1-Flash", result.Stdout);
        Assert.Contains("      Model ID: user-tier-model", ProfileBlock(result.Stdout, "  - user-tier-only:"));
        Assert.Contains("      Model ID: project-model", ProfileBlock(result.Stdout, "  - project-only:"));
    }

    [Fact]
    public async Task Program_ProfilesCommand_RedactsLiteralSecretsAndKeepsEnvReferences()
    {
        var result = await RunInProjectAsync("""
            {
                "profiles": {
                    "literal-top": {
                        "modelId": "literal-top-model",
                        "apiKey": "sk-live-top-123"
                    },
                    "literal-provider": {
                        "modelId": "literal-provider-model",
                        "provider": {
                            "endpoint": "https://example.test/v1/",
                            "apiKey": "sk-live-provider-456"
                        },
                        "extras": {
                            "api_key": "abc-extra-secret",
                            "header:Authorization": "Bearer xyz-header-secret",
                            "x-auth-token": "t-token-secret",
                            "top_k": 40,
                            "provider": { "order": ["alpha-route"], "secret": "nested-secret-value" }
                        }
                    },
                    "mixed-value": {
                        "modelId": "mixed-model",
                        "apiKey": "Bearer ${SOME_TOKEN}"
                    },
                    "env-ref": {
                        "modelId": "env-ref-model",
                        "apiKey": "${MY_REF_API_KEY}",
                        "extras": { "header:X-Key": "${HEADER_REF}" }
                    }
                }
            }
            """, ["profiles"]);

        Assert.True(result.ExitCode == 0, result.Stderr);
        string output = result.Stdout;
        Assert.DoesNotContain("sk-live-top-123", output);
        Assert.DoesNotContain("sk-live-provider-456", output);
        Assert.DoesNotContain("abc-extra-secret", output);
        Assert.DoesNotContain("xyz-header-secret", output);
        Assert.DoesNotContain("t-token-secret", output);
        Assert.DoesNotContain("nested-secret-value", output);
        Assert.DoesNotContain("${SOME_TOKEN}", output);
        Assert.Contains("Provider ApiKey: [redacted]", output);
        Assert.Contains("api_key=[redacted]", output);
        Assert.Contains("header:Authorization=[redacted]", output);
        Assert.Contains("x-auth-token=[redacted]", output);
        Assert.Contains("secret=[redacted]", output);

        Assert.Contains("https://example.test/v1/", output);
        Assert.Contains("top_k=40", output);
        Assert.Contains("alpha-route", output);
        Assert.Contains("Provider ApiKey: ${MY_REF_API_KEY}", output);
        Assert.Contains("header:X-Key=${HEADER_REF}", output);
    }

    [Fact]
    public async Task Program_ProfileWithUnsetEnvironmentVariable_ExitsWithCode2AndNamesVariable()
    {
        string unsetVar = "UNSET_VAR_CLI_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVar, null);

        var result = await RunInProjectAsync($$"""
            {
                "profiles": {
                    "broken-env-profile": {
                        "modelId": "test",
                        "apiKey": "${{{unsetVar}}}"
                    }
                }
            }
            """, ["--profile", "broken-env-profile"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(unsetVar, result.Stderr);
    }

    // An unknown key, a wrong provider.auth, an unknown protocol (for a run and for the listing alike) and two profile
    // names that differ only in case (DW-192) are settings errors at load, before any request: exit 2, naming the file
    // and the key or name.
    [Theory]
    [InlineData("""{ "invalidConfigKey": "oops" }""", "invalidConfigKey")]
    [InlineData("""{ "defaultProfile": "sub", "profiles": { "sub": { "protocol": "responses", "provider": { "auth": "google" } } } }""",
        "profiles.sub.provider.auth", "--prompt", "hi")]
    [InlineData("""{ "defaultProfile": "sub", "profiles": { "sub": { "protocol": "chat-completions", "provider": { "auth": "chatgpt" } } } }""",
        "profiles.sub.provider.auth", "--prompt", "hi")]
    [InlineData("""{ "defaultProfile": "sub", "profiles": { "sub": { "modelId": "m", "protocol": "anthropic-messages" } } }""",
        "profiles.sub.protocol", "-p", "hi", "--profile", "sub")]
    [InlineData("""{ "defaultProfile": "sub", "profiles": { "sub": { "modelId": "m", "protocol": "anthropic-messages" } } }""",
        "profiles.sub.protocol", "profiles")]
    [InlineData("""{ "profiles": { "Kimi K3": { "modelId": "first" }, "KIMI K3": { "modelId": "second" } } }""",
        "KIMI K3", "--list-profiles")]
    public async Task InvalidSettings_Exit2_NamingTheFileAndTheKey(string settingsJson, string key, params string[] args)
    {
        var result = await RunInProjectAsync(settingsJson, args);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(ProjectSettings, result.Stderr);
        Assert.Contains(key, result.Stderr);
        Assert.DoesNotContain("no network in test", result.Stderr);
        Assert.Equal("", result.Stdout);
    }

    // A project profile keyed "KIMI K3" replaces the built-in "Kimi K3" and is listed once, under the project's
    // spelling; --profile and defaultProfile in yet another case resolve to it, and the unset-variable error names the
    // settings key, not the spelling typed.
    [Fact]
    public async Task ProfileNames_MatchCaseInsensitively_AndAProjectOverrideInAnotherCaseReplacesTheBuiltIn()
    {
        string unsetVar = "UNSET_VAR_CLI_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVar, null);
        string settingsJson = $$"""
            {
                "defaultProfile": "kimi k3",
                "profiles": { "KIMI K3": { "modelId": "project-kimi", "apiKey": "${{{unsetVar}}}" } }
            }
            """;

        var listing = await RunInProjectAsync(settingsJson, ["--list-profiles"]);

        Assert.True(listing.ExitCode == 0, listing.Stderr);
        var lines = Lines(listing.Stdout);
        Assert.Single(lines, line => line == "  - KIMI K3:");
        Assert.DoesNotContain("  - Kimi K3:", lines);
        Assert.Contains("      Model ID: project-kimi", ProfileBlock(listing.Stdout, "  - KIMI K3:"));

        foreach (string[] args in new[] { new[] { "--profile", "kimi k3", "--prompt", "hi" }, ["--prompt", "hi"] })
        {
            var result = await RunInProjectAsync(settingsJson, args);

            Assert.Equal(2, result.ExitCode);
            string line = Assert.Single(Lines(result.Stderr), l => l.Contains(unsetVar, StringComparison.Ordinal));
            Assert.Contains("'KIMI K3'", line);
            Assert.DoesNotContain("'kimi k3'", result.Stderr);
            Assert.DoesNotContain("'Kimi K3'", result.Stderr);
        }
    }
}
