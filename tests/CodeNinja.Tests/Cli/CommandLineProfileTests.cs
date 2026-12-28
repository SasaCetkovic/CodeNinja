using System.Text.Json.Nodes;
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
    private string UserSettings => Path.Combine(UserRoot, "config", "codeninja", "settings.json");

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
        while (end < lines.Length && lines[end].Length > 0 && !lines[end].StartsWith("  - ", StringComparison.Ordinal))
        {
            end++;
        }
        return lines[start..end];
    }

    // A profile element on the custom provider acme, as the settings files of these tests write it, and that provider.
    private static string Custom(string name, string model, string extra = "") =>
        $$"""{ "name": "{{name}}", "type": "main", "provider": "acme", "model": "{{model}}"{{extra}} }""";

    private const string Acme = """ "providers": { "acme": { "endpoint": "https://acme.example/v1" } } """;

    // The listing merges the shipped profiles, which the first run seeds into the user tier (read from the run's
    // XDG_CONFIG_HOME, DW-154), with a profile the user added there and the project tier (the temp project, never this
    // checkout's, DW-161), in layer order. The user's profile names a provider only the project defines, which resolves
    // since providers are checked once the layers are merged.
    [Theory]
    [InlineData("profiles")]
    [InlineData("profiles", "list")]
    [InlineData("--list-profiles")]
    public async Task Listing_ShowsShippedUserAndProjectProfiles_AndExits0(params string[] args)
    {
        Assert.Equal(0, (await RunInProjectAsync("{}", ["profiles"])).ExitCode);
        var user = JsonNode.Parse(File.ReadAllText(UserSettings))!;
        user["profiles"]!.AsArray().Add(JsonNode.Parse(Custom("user-tier-only", "user-tier-model")));
        File.WriteAllText(UserSettings, user.ToJsonString());

        var result = await RunInProjectAsync($$"""{ {{Acme}}, "profiles": [ {{Custom("project-only", "project-model")}} ] }""", args);

        Assert.True(result.ExitCode == 0, result.Stderr);
        string[] headers = Lines(result.Stdout).Where(line => line.StartsWith("  - ", StringComparison.Ordinal)).ToArray();
        Assert.Equal("  - GLM-5.3:", headers[0]);
        Assert.Equal(["  - opencode:", "  - user-tier-only:", "  - project-only:"], headers[^3..]);
        Assert.Equal(13, headers.Length);
        Assert.Contains("      Model: user-tier-model", ProfileBlock(result.Stdout, "  - user-tier-only:"));
        Assert.Contains("      Model: project-model", ProfileBlock(result.Stdout, "  - project-only:"));
        Assert.Contains("      Endpoint: https://acme.example/v1", ProfileBlock(result.Stdout, "  - user-tier-only:"));
    }

    // Each listing block names the profile's type, provider, model, effort, cost and description, then its provider's
    // filled-in endpoint and key reference (unexpanded) and the request settings, each only when set.
    [Fact]
    public async Task Listing_ShowsTheDecisionFields_AndTheProvidersDefaults()
    {
        var result = await RunInProjectAsync("""
            { "providers": { "sub-proxy": { "endpoint": "https://proxy.example/codex", "auth": "chatgpt" } },
              "profiles": [
              { "name": "fast", "type": "sub", "provider": "deepseek", "model": "deepseek-flash", "effort": "high", "cost": "economy",
                "description": "Quick,\n  mechanical edits." },
              { "name": "cx", "type": "sub", "provider": "codex" },
              { "name": "proxied", "type": "main", "provider": "sub-proxy", "model": "gpt" }
            ] }
            """, ["profiles"]);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(
        [
            "  - fast:",
            "      Type: sub",
            "      Provider: deepseek",
            "      Model: deepseek-flash",
            "      Effort: high",
            "      Cost: economy",
            "      Description: Quick, mechanical edits.",
            "      Endpoint: https://api.deepseek.com/v1",
            "      API Key: ${DEEPSEEK_API_KEY}",
            "      Protocol: chat-completions"
        ], ProfileBlock(result.Stdout, "  - fast:"));
        Assert.Equal(["  - cx:", "      Type: sub", "      Provider: codex", "      Effort: low|medium|high|xhigh|max"],
            ProfileBlock(result.Stdout, "  - cx:"));
        Assert.DoesNotContain(ProfileBlock(result.Stdout, "  - opencode:"), line => line.Contains("Effort:", StringComparison.Ordinal));
        string[] chatGpt = ProfileBlock(result.Stdout, "  - chatgpt/gpt-6.3-astra:");
        Assert.Contains("      Effort: high|low|medium|xhigh", chatGpt);
        Assert.Contains("      Cost: subscription", chatGpt);
        Assert.Contains("      Endpoint: https://chatgpt.com/backend-api/codex", chatGpt);
        Assert.Contains("      Needs: codeninja login chatgpt", chatGpt);
        Assert.DoesNotContain(chatGpt, line => line.Contains("API Key", StringComparison.Ordinal));
        // A user-defined provider with auth "chatgpt" signs in too, on the Responses protocol its blank one means.
        Assert.Equal(
        [
            "  - proxied:", "      Type: main", "      Provider: sub-proxy", "      Model: gpt", "      Effort: low|medium|high|xhigh|max",
            "      Endpoint: https://proxy.example/codex", "      Needs: codeninja login chatgpt", "      Protocol: responses"
        ], ProfileBlock(result.Stdout, "  - proxied:"));
    }

    [Fact]
    public async Task Program_ProfilesCommand_RedactsLiteralSecretsAndKeepsEnvReferences()
    {
        var result = await RunInProjectAsync("""
            {
                "providers": {
                    "acme-top": { "endpoint": "https://acme.example/v1", "apiKey": "sk-live-top-123" },
                    "acme-provider": { "endpoint": "https://example.test/v1/", "apiKey": "sk-live-provider-456" },
                    "acme-mixed": { "endpoint": "https://acme.example/v1", "apiKey": "Bearer ${SOME_TOKEN}" },
                    "acme-ref": { "endpoint": "https://acme.example/v1", "apiKey": "${MY_REF_API_KEY}" }
                },
                "profiles": [
                    { "name": "literal-top", "type": "main", "provider": "acme-top", "model": "literal-top-model" },
                    {
                        "name": "literal-provider", "type": "main", "provider": "acme-provider",
                        "model": "literal-provider-model",
                        "extras": {
                            "api_key": "abc-extra-secret",
                            "header:Authorization": "Bearer xyz-header-secret",
                            "x-auth-token": "t-token-secret",
                            "headers": {
                                "X-Custom": "literal-nested-header-val",
                                "Authorization": "Bearer ${NESTED_MIXED_REF}",
                                "X-Pure-Ref": "${NESTED_PURE_REF}"
                            },
                            "top_k": 40,
                            "provider": { "order": ["alpha-route"], "secret": "nested-secret-value" }
                        }
                    },
                    { "name": "mixed-value", "type": "main", "provider": "acme-mixed", "model": "mixed-model" },
                    {
                        "name": "env-ref", "type": "main", "provider": "acme-ref", "model": "env-ref-model",
                        "extras": { "header:X-Key": "${HEADER_REF}" }
                    }
                ]
            }
            """, ["profiles"]);

        Assert.True(result.ExitCode == 0, result.Stderr);
        string output = result.Stdout;
        Assert.DoesNotContain("sk-live-top-123", output);
        Assert.DoesNotContain("sk-live-provider-456", output);
        Assert.DoesNotContain("abc-extra-secret", output);
        Assert.DoesNotContain("xyz-header-secret", output);
        Assert.DoesNotContain("t-token-secret", output);
        Assert.DoesNotContain("literal-nested-header-val", output);
        Assert.DoesNotContain("${NESTED_MIXED_REF}", output);
        Assert.DoesNotContain("nested-secret-value", output);
        Assert.DoesNotContain("${SOME_TOKEN}", output);
        Assert.Contains("      API Key: [redacted]", ProfileBlock(output, "  - literal-top:"));
        Assert.Contains("      API Key: [redacted]", ProfileBlock(output, "  - literal-provider:"));
        Assert.Contains("      API Key: [redacted]", ProfileBlock(output, "  - mixed-value:"));
        Assert.Contains("api_key=[redacted]", output);
        Assert.Contains("header:Authorization=[redacted]", output);
        Assert.Contains("x-auth-token=[redacted]", output);
        Assert.Contains("headers={X-Custom=[redacted], Authorization=[redacted], X-Pure-Ref=${NESTED_PURE_REF}}", output);
        Assert.Contains("secret=[redacted]", output);

        Assert.Contains("https://example.test/v1/", output);
        Assert.Contains("top_k=40", output);
        Assert.Contains("alpha-route", output);
        Assert.Contains("      API Key: ${MY_REF_API_KEY}", ProfileBlock(output, "  - env-ref:"));
        Assert.Contains("header:X-Key=${HEADER_REF}", output);
    }

    [Fact]
    public async Task Program_ProfileWithUnsetEnvironmentVariable_ExitsWithCode2AndNamesVariable()
    {
        string unsetVar = "UNSET_VAR_CLI_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVar, null);
        var result = await RunInProjectAsync($$"""
            { "providers": { "acme": { "endpoint": "https://acme.example/v1", "apiKey": "${{{unsetVar}}}" } },
              "profiles": [ {{Custom("broken-env-profile", "test")}} ] }
            """, ["--profile", "broken-env-profile"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(unsetVar, result.Stderr);
    }

    // An unknown key, a key of the old object form, a ChatGPT sign-in provider with a key or another protocol, an unknown
    // protocol (for a run and for the listing alike), a protocol on a profile, the old providers.maxRepairs, a provider no
    // layer defines, and two profile names that differ only in case (DW-192) are settings errors at load, before any
    // request: exit 2, naming the file and the key.
    [Theory]
    [InlineData("""{ "invalidConfigKey": "oops" }""", "invalidConfigKey")]
    [InlineData("""{ "providers": { "sub": { "auth": "chatgpt", "apiKey": "k" } } }""", "providers.sub.apiKey", "--prompt", "hi")]
    [InlineData("""{ "providers": { "sub": { "auth": "chatgpt", "protocol": "chat-completions" } } }""", "providers.sub.protocol", "--prompt", "hi")]
    [InlineData("""{ "providers": { "sub": { "endpoint": "https://e", "protocol": "anthropic-messages" } } }""", "providers.sub.protocol",
        "-p", "hi", "--profile", "sub")]
    [InlineData("""{ "providers": { "sub": { "endpoint": "https://e", "protocol": "anthropic-messages" } } }""", "providers.sub.protocol", "profiles")]
    [InlineData("""{ "profiles": [ { "name": "sub", "type": "main", "provider": "zhipu", "model": "m", "protocol": "anthropic" } ] }""",
        "profiles[0].protocol", "profiles")]
    [InlineData("""{ "providers": { "maxRepairs": 2 } }""", "providers.maxRepairs", "-p", "hi")]
    [InlineData("""{ "profiles": [ { "name": "x", "type": "main", "provider": "nowhere", "model": "m" } ] }""", "profiles[0].provider", "profiles")]
    [InlineData("""{ "profiles": [ { "name": "sub", "type": "main", "provider": "zhipu", "modelId": "m" } ] }""",
        "profiles[0].modelId", "-p", "hi")]
    [InlineData("""{ "profiles": [ { "name": "Kimi K3", "type": "main", "provider": "moonshot", "model": "first" }, { "name": "KIMI K3", "type": "main", "provider": "moonshot", "model": "second" } ] }""",
        "profiles[1].name", "--list-profiles")]
    public async Task InvalidSettings_Exit2_NamingTheFileAndTheKey(string settingsJson, string key, params string[] args)
    {
        var result = await RunInProjectAsync(settingsJson, args);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(ProjectSettings, result.Stderr);
        Assert.Contains($"(key '{key}')", result.Stderr);
        Assert.DoesNotContain("no network in test", result.Stderr);
        Assert.Equal("", result.Stdout);
    }

    // A project profile named "KIMI K3.1 PRO" replaces the shipped "Kimi K3.1 Pro" in its place and is listed once, under the
    // project's spelling; --profile and defaultProfile in yet another case resolve to it, and the unset-variable error
    // names the settings name, not the spelling typed.
    [Fact]
    public async Task ProfileNames_MatchCaseInsensitively_AndAProjectOverrideInAnotherCaseReplacesTheShippedOne()
    {
        string unsetVar = "UNSET_VAR_CLI_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVar, null);
        string settingsJson = $$"""
            {
                "defaultProfile": "kimi k3.1 pro",
                "providers": { "moonshot-unset": { "endpoint": "https://api.moonshot.cn/v1", "apiKey": "${{{unsetVar}}}" } },
                "profiles": [ { "name": "KIMI K3.1 PRO", "type": "main", "provider": "moonshot-unset", "model": "project-kimi" } ]
            }
            """;

        var listing = await RunInProjectAsync(settingsJson, ["--list-profiles"]);

        Assert.True(listing.ExitCode == 0, listing.Stderr);
        var lines = Lines(listing.Stdout);
        Assert.Single(lines, line => line == "  - KIMI K3.1 PRO:");
        Assert.DoesNotContain("  - Kimi K3.1 Pro:", lines);
        Assert.Equal(["  - GLM-5.3:", "  - DeepSeek-V4.1-Flash-1214:", "  - KIMI K3.1 PRO:"],
            lines.Where(line => line.StartsWith("  - ", StringComparison.Ordinal)).Take(3));
        Assert.Contains("      Model: project-kimi", ProfileBlock(listing.Stdout, "  - KIMI K3.1 PRO:"));

        foreach (string[] args in new[] { new[] { "--profile", "kimi k3.1 pro", "--prompt", "hi" }, ["--prompt", "hi"] })
        {
            var result = await RunInProjectAsync(settingsJson, args);

            Assert.Equal(2, result.ExitCode);
            string line = Assert.Single(Lines(result.Stderr), l => l.Contains(unsetVar, StringComparison.Ordinal));
            Assert.Contains("'KIMI K3.1 PRO'", line);
            Assert.DoesNotContain("'kimi k3.1 pro'", result.Stderr);
            Assert.DoesNotContain("'Kimi K3.1 Pro'", result.Stderr);
        }
    }
}
