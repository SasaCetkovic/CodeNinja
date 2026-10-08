using System.Globalization;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Config;
using Xunit;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class CommandLineProfileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-profile-" + Guid.NewGuid().ToString("N"));
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly HermeticUserConfig _userConfig;

    // The direct Program.Main calls below load settings: keep the developer's user tier and ~/.claude out (DW-154).
    // A test that sets no project root of its own runs in the fixture's temp project, whose marker profile
    // fixture-project-only shows that the listing read it rather than the checkout's project tier (DW-161).
    public CommandLineProfileTests()
    {
        string project = Path.Combine(_root, "project");
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        File.WriteAllText(Path.Combine(project, ".codeninja", "settings.json"), """
            {
                "profiles": {
                    "fixture-project-only": { "modelId": "fixture-project-model" }
                }
            }
            """);
        _userConfig = new HermeticUserConfig(_root);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", project);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        _userConfig.Dispose();
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    // DW-154: the profile listing reads the user tier from the fixture's XDG_CONFIG_HOME.
    [Fact]
    public void Program_ProfilesCommand_ListsProfileFromFixtureUserSettings()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_userConfig.UserSettingsPath)!);
        File.WriteAllText(_userConfig.UserSettingsPath, """
            {
                "profiles": {
                    "user-tier-only": { "modelId": "user-tier-model" }
                }
            }
            """);
        var originalOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            int exitCode = Program.Main(new[] { "profiles" });

            Assert.Equal(0, exitCode);
            Assert.Contains("      Model ID: user-tier-model", ProfileBlock(sw.ToString(), "  - user-tier-only:"));
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void Program_ProfilesCommand_ListsProfilesAndExitsWithZero()
    {
        var originalOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            int exitCode = Program.Main(new[] { "profiles" });
            Assert.Equal(0, exitCode);
            string output = sw.ToString();

            Assert.Contains("GLM-5.3", output);
            Assert.Contains("DeepSeek-V4.1-Flash", output);
            Assert.Contains("Kimi K3", output);
            Assert.Contains("Qwen3.8", output);
            Assert.Contains("  - fixture-project-only:", Lines(output));
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void Program_ListProfilesOption_ExitsWithZero()
    {
        var originalOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            int exitCode = Program.Main(new[] { "--list-profiles" });
            Assert.Equal(0, exitCode);
            string output = sw.ToString();

            Assert.Contains("GLM-5.3", output);
            Assert.Contains("DeepSeek-V4.1-Flash", output);
            Assert.Contains("  - fixture-project-only:", Lines(output));
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void Program_ProfileWithUnsetEnvironmentVariable_ExitsWithCode2AndNamesVariable()
    {
        string unsetVar = "UNSET_VAR_CLI_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVar, null);

        string tempDir = Path.Combine(Path.GetTempPath(), "cli_test_" + Guid.NewGuid().ToString("N"));
        string codeNinjaDir = Path.Combine(tempDir, ".codeninja");
        Directory.CreateDirectory(codeNinjaDir);

        var originalErr = Console.Error;
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        using var swErr = new StringWriter();
        Console.SetError(swErr);

        try
        {
            File.WriteAllText(Path.Combine(codeNinjaDir, "settings.json"), $$"""
            {
                "profiles": {
                    "broken-env-profile": {
                        "modelId": "test",
                        "apiKey": "${{{unsetVar}}}"
                    }
                }
            }
            """);

            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", tempDir);

            int exitCode = Program.Main(new[] { "--profile", "broken-env-profile" });
            Assert.Equal(2, exitCode);

            string errOutput = swErr.ToString();
            Assert.Contains(unsetVar, errOutput);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            Console.SetError(originalErr);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void Program_SettingsWithUnknownKey_ExitsWithCode2AndNamesFileAndKey()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cli_test_invalid_" + Guid.NewGuid().ToString("N"));
        string codeNinjaDir = Path.Combine(tempDir, ".codeninja");
        Directory.CreateDirectory(codeNinjaDir);

        var originalErr = Console.Error;
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        using var swErr = new StringWriter();
        Console.SetError(swErr);

        try
        {
            string badFile = Path.Combine(codeNinjaDir, "settings.json");
            File.WriteAllText(badFile, """
            {
                "invalidConfigKey": "oops"
            }
            """);

            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", tempDir);

            int exitCode = Program.Main(Array.Empty<string>());
            Assert.Equal(2, exitCode);

            string errOutput = swErr.ToString();
            Assert.Contains(badFile, errOutput);
            Assert.Contains("invalidConfigKey", errOutput);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            Console.SetError(originalErr);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void Program_McpFileWithLoneSurrogateKeyName_ExitsWithCode2AndNamesContainingKey()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cli_test_surrogate_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        var originalErr = Console.Error;
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        using var swErr = new StringWriter();
        Console.SetError(swErr);

        try
        {
            // File text: \ud800 is a JSON escape for an unpaired high surrogate.
            File.WriteAllText(Path.Combine(tempDir, ".mcp.json"), """{"mcpServers":{"a\ud800":{"command":"c"}}}""");

            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", tempDir);

            int exitCode = Program.Main(Array.Empty<string>());
            Assert.Equal(2, exitCode);

            string errOutput = swErr.ToString();
            Assert.Contains("Error in settings file", errOutput);
            Assert.Contains("(key 'mcpServers')", errOutput);
            McpSettingsTests.AssertSafeLabelText(errOutput.TrimEnd('\r', '\n'));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            Console.SetError(originalErr);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    private sealed class AllPresentProcessRunner : IProcessRunner
    {
        public ProcessResult Run(string fileName, string arguments, string? workingDirectory = null) =>
            new(0, "ripgrep 15.0.0", string.Empty);
    }

    // Runs `--prompt hi` in a project whose .codeninja/settings.json is settingsJson, with git, bash and rg present.
    private static ProgramHarness.Result RunPromptInProject(string settingsJson) =>
        RunInProject(settingsJson, ["--prompt", "hi"], out _);

    // Runs Main with args in a project whose .codeninja/settings.json is settingsJson, with git, bash and rg present.
    // The project is a fresh temp directory, or a directory named projectDirName inside one; projectRoot is its full
    // path (deleted again on return). typedLines attach a terminal through ProgramHarness, so the REPL path is taken.
    private static ProgramHarness.Result RunInProject(
        string settingsJson,
        string[] args,
        out string projectRoot,
        IReadOnlyList<string>? typedLines = null,
        string? projectDirName = null)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cli_test_label_" + Guid.NewGuid().ToString("N"));
        projectRoot = Path.GetFullPath(projectDirName == null ? tempDir : Path.Combine(tempDir, projectDirName));
        string codeNinjaDir = Path.Combine(projectRoot, ".codeninja");
        Directory.CreateDirectory(codeNinjaDir);
        var originalCheckerFactory = Program.EnvironmentCheckerFactoryOverride;
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

        try
        {
            File.WriteAllText(Path.Combine(codeNinjaDir, "settings.json"), settingsJson);
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", projectRoot);
            Program.EnvironmentCheckerFactoryOverride = () => new EnvironmentChecker(
                processRunner: new AllPresentProcessRunner(),
                isWindows: () => false,
                isMacOS: () => false);
            return ProgramHarness.Run(args, typedLines,
                clientFactory: _ => throw new InvalidOperationException("no network in test"));
        }
        finally
        {
            Program.EnvironmentCheckerFactoryOverride = originalCheckerFactory;
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    // Splits captured console output into lines without their line terminators.
    private static string[] Lines(string output) =>
        output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

    // Asserts that no line of captured stdout or stderr holds a control (Cc) or format (Cf) character.
    private static void AssertSafeLines(string output)
    {
        foreach (string line in Lines(output))
        {
            McpSettingsTests.AssertSafeLabelText(line);
        }
    }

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

    // The last block of the listing runs to the end of the output, so drop the empty line after the final newline.
    private static string[] ListedBlock(string output, string header) =>
        ProfileBlock(output, header).Where(line => line.Length > 0).ToArray();

    // DW-139: a lone surrogate in a profile's extras is a settings error at load, before any request.
    [Fact]
    public void Program_ExtrasWithLoneSurrogateValue_ExitsWithCode2AndNamesItsKey()
    {
        // File text: \ud800 is a JSON escape for an unpaired high surrogate.
        var result = RunPromptInProject("""{"profiles":{"p":{"extras":{"x":"\ud800"}}}}""");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("(key 'profiles.p.extras.x')", result.Stderr);
        AssertSafeLines(result.Stderr);
    }

    // DW-138: a defaultProfile with terminal escapes is labelled in the not-found error.
    [Fact]
    public void Program_UnknownDefaultProfileWithEscapes_ExitsWithCode2AndLabelsName()
    {
        // File text: \u001b and \u0007 are JSON escapes for ESC and BEL.
        var result = RunPromptInProject("""{"defaultProfile":"x\u001b]0;t\u0007"}""");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Profile 'x_]0;t_' not found in settings.", result.Stderr);
        AssertSafeLines(result.Stderr);
    }

    // DW-138: a profile name with control and format characters is labelled in the unset-variable error.
    [Fact]
    public void Program_DefaultProfileWithUnsetVariableAndEscapedName_ExitsWithCode2AndLabelsName()
    {
        string unsetVar = "UNSET_VAR_CLI_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVar, null);

        // File text: \u001b and \u202e are JSON escapes for ESC and RLO.
        var result = RunPromptInProject($$"""
            {
                "defaultProfile": "p\u001b\u202e",
                "profiles": { "p\u001b\u202e": { "modelId": "m", "apiKey": "${{{unsetVar}}}" } }
            }
            """);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"Environment variable '{unsetVar}' referenced in profile 'p__' is not set.", result.Stderr);
        AssertSafeLines(result.Stderr);
    }

    [Fact]
    public void Program_ProfilesCommand_RedactsLiteralSecretsAndKeepsEnvReferences()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cli_test_redact_" + Guid.NewGuid().ToString("N"));
        string codeNinjaDir = Path.Combine(tempDir, ".codeninja");
        Directory.CreateDirectory(codeNinjaDir);

        var originalOut = Console.Out;
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        using var sw = new StringWriter();
        Console.SetOut(sw);

        try
        {
            File.WriteAllText(Path.Combine(codeNinjaDir, "settings.json"), """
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
            """);

            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", tempDir);

            int exitCode = Program.Main(new[] { "profiles" });
            Assert.Equal(0, exitCode);
            string output = sw.ToString();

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
        finally
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            Console.SetOut(originalOut);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void Program_ProfilesCommand_BuiltInProfilesShowEnvReferenceAndNonSecretExtras()
    {
        var originalOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            int exitCode = Program.Main(new[] { "profiles" });
            Assert.Equal(0, exitCode);
            string output = sw.ToString();

            Assert.Contains("Provider ApiKey: ${ZHIPU_API_KEY}", output);
            Assert.Contains("preserve_thinking=True", output);
            Assert.DoesNotContain("[redacted]", output);
            Assert.Contains("  - fixture-project-only:", Lines(output));
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void Program_ProfilesCommand_ProfileWithoutKeyOmitsApiKeyLine()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cli_test_nokey_" + Guid.NewGuid().ToString("N"));
        string codeNinjaDir = Path.Combine(tempDir, ".codeninja");
        Directory.CreateDirectory(codeNinjaDir);

        var originalOut = Console.Out;
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        using var sw = new StringWriter();
        Console.SetOut(sw);

        try
        {
            File.WriteAllText(Path.Combine(codeNinjaDir, "settings.json"), """
            {
                "profiles": {
                    "no-key": { "modelId": "no-key-model" }
                }
            }
            """);

            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", tempDir);

            int exitCode = Program.Main(new[] { "profiles" });
            Assert.Equal(0, exitCode);
            string output = sw.ToString();

            // Built-in profiles are listed too, so cut the block at the next profile header.
            const string header = "  - no-key:";
            int start = output.IndexOf(header, StringComparison.Ordinal);
            Assert.True(start >= 0, output);
            int next = output.IndexOf(Environment.NewLine + "  - ", start + header.Length, StringComparison.Ordinal);
            string noKeyBlock = next < 0 ? output[start..] : output[start..next];
            Assert.Contains("Model ID: no-key-model", noKeyBlock);
            Assert.DoesNotContain("Provider ApiKey", noKeyBlock);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            Console.SetOut(originalOut);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    // DW-194: a line whose value the profile does not set is left out, so no label is printed with nothing after it.
    [Fact]
    public void Program_ProfilesCommand_OmitsEveryLineWhoseValueTheProfileDoesNotSet()
    {
        var result = RunInProject("""
            {
                "profiles": {
                    "no-key": { "modelId": "no-key-model" },
                    "noid": { "provider": {} }
                }
            }
            """, ["profiles"], out _);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            ["  - no-key:", "      Model ID: no-key-model", "      Protocol: chat-completions"],
            ListedBlock(result.Stdout, "  - no-key:"));
        Assert.Equal(
            ["  - noid:", "      Protocol: chat-completions"],
            ListedBlock(result.Stdout, "  - noid:"));
    }

    // DW-196: the Sampling line names only the members the profile sets, and is left out when it sets none.
    [Fact]
    public void Program_ProfilesCommand_ListsOnlyTheSamplingMembersTheProfileSets()
    {
        var result = RunInProject("""
            {
                "profiles": {
                    "all-set": { "modelId": "all-model", "sampling": { "temperature": 2, "topP": 1, "topK": 20 } },
                    "part-set": { "modelId": "part-model", "sampling": { "temperature": 1, "topK": 40 } },
                    "none-set": { "modelId": "none-model", "sampling": {} }
                }
            }
            """, ["profiles"], out _);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            ["  - all-set:", "      Model ID: all-model", "      Protocol: chat-completions", "      Sampling: Temperature=2, TopP=1, TopK=20"],
            ListedBlock(result.Stdout, "  - all-set:"));
        Assert.Equal(
            ["  - part-set:", "      Model ID: part-model", "      Protocol: chat-completions", "      Sampling: Temperature=1, TopK=40"],
            ListedBlock(result.Stdout, "  - part-set:"));
        Assert.Equal(
            ["  - none-set:", "      Model ID: none-model", "      Protocol: chat-completions"],
            ListedBlock(result.Stdout, "  - none-set:"));
    }

    // Story 14.2: the listing shows provider.auth for a profile that sets it, and only for that profile.
    [Theory]
    [InlineData("profiles")]
    [InlineData("--list-profiles")]
    public void Program_ProfileListing_PrintsProviderAuth_OnlyForAProfileThatSetsIt(string command)
    {
        var result = RunInProject("""
            {
                "profiles": {
                    "sub": { "modelId": "gpt-fixture", "protocol": "responses", "provider": { "auth": "chatgpt" } },
                    "keyed": { "modelId": "gpt-keyed", "protocol": "responses", "provider": { "endpoint": "https://e.test/v1", "apiKey": "literal-key" } }
                }
            }
            """, [command], out _);

        Assert.Equal(0, result.ExitCode);
        string[] sub = ProfileBlock(result.Stdout, "  - sub:");
        Assert.Contains("      Provider Auth: chatgpt", sub);
        Assert.Contains("      Protocol: responses", sub);
        // Between the key line and the protocol line, like the other provider lines; Story 14.3 puts the line that
        // names the sign-in command directly after it.
        Assert.Equal(Array.IndexOf(sub, "      Provider Auth: chatgpt") + 1, Array.IndexOf(sub, "      Needs: codeninja login chatgpt"));
        Assert.Equal(Array.IndexOf(sub, "      Provider Auth: chatgpt") + 2, Array.IndexOf(sub, "      Protocol: responses"));
        Assert.DoesNotContain(ProfileBlock(result.Stdout, "  - keyed:"),
            line => line.Contains("Provider Auth", StringComparison.Ordinal) || line.Contains("Needs:", StringComparison.Ordinal));
        AssertSafeLines(result.Stdout);
    }

    // Story 14.2: a wrong provider.auth value or combination is a settings error at startup, naming file and key.
    [Theory]
    [InlineData("""{ "protocol": "responses", "provider": { "auth": "google" } }""")]
    [InlineData("""{ "protocol": "chat-completions", "provider": { "auth": "chatgpt" } }""")]
    [InlineData("""{ "protocol": "responses", "apiKey": "k", "provider": { "auth": "chatgpt" } }""")]
    [InlineData("""{ "protocol": "responses", "provider": { "auth": "chatgpt", "apiKey": "k" } }""")]
    public void Program_BadProviderAuth_ExitsWithCode2AndNamesFileAndKey(string profile)
    {
        var result = RunInProject($$"""{ "defaultProfile": "sub", "profiles": { "sub": {{profile}} } }""", ["--prompt", "hi"], out string projectRoot);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("(key 'profiles.sub.provider.auth')", result.Stderr);
        Assert.Contains(Path.Combine(projectRoot, ".codeninja", "settings.json"), result.Stderr);
        AssertSafeLines(result.Stderr);
    }

    // A protocol outside chat-completions, responses and anthropic is a settings error at startup, before any request,
    // for a one-shot run and for the profile listing alike; the message names the file, the key and the accepted values.
    // File text: \u202e is a JSON escape for RLO, which the error labels.
    [Theory]
    [InlineData("anthropic-messages", "-p hi --profile sub")]
    [InlineData("anthropic-messages", "profiles")]
    [InlineData("anthropic-messages", "--list-profiles")]
    [InlineData("responses ", "--prompt hi")]
    [InlineData("chat\\u202e", "--prompt hi")]
    [InlineData("chat\\u202e", "profiles")]
    public void Program_UnknownProtocol_ExitsWithCode2AndNamesFileKeyAndAcceptedValues(string protocol, string command)
    {
        var result = RunInProject(
            $$"""{ "defaultProfile": "sub", "profiles": { "sub": { "modelId": "m", "protocol": "{{protocol}}" } } }""",
            command.Split(' '), out string projectRoot);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(Path.Combine(projectRoot, ".codeninja", "settings.json"), result.Stderr);
        Assert.Contains("(key 'profiles.sub.protocol')", result.Stderr);
        Assert.Contains("is not supported; protocol must be 'chat-completions', 'responses' or 'anthropic'", result.Stderr);
        Assert.DoesNotContain("no network in test", result.Stderr);
        Assert.Equal("", result.Stdout);
        AssertSafeLines(result.Stderr);
    }

    // File text: \u001b, \u0007 and \u000b are JSON escapes for ESC, BEL and VT. VT is whitespace, so a protocol of
    // only VT loads as blank and is still printed, labelled.
    private const string EscapedProfileSettings = """
        {
            "profiles": {
                "x\u001b]0;t\u0007": {
                    "modelId": "m\u001bid",
                    "apiKey": "${K}\n",
                    "provider": { "endpoint": "https://e.test/\u0007v1" },
                    "protocol": "Chat-Completions",
                    "reasoningEffort": "h\u0007",
                    "promptVariant": "v\u001b",
                    "extras": { "k\u001b": "v\u0007", "n": { "a\u0007": ["b\u001b"] }, "api_key\u0007": "s\u001b" }
                },
                "vt-protocol": {
                    "modelId": "vt-model",
                    "protocol": "\u000b"
                }
            }
        }
        """;

    // DW-142: every settings string the profile listing prints is labelled, after secret redaction.
    [Theory]
    [InlineData("profiles")]
    [InlineData("profiles list")]
    [InlineData("--list-profiles")]
    public void Program_ProfileListing_LabelsSettingsText(string command)
    {
        var result = RunInProject(EscapedProfileSettings, command.Split(' '), out _);

        Assert.Equal(0, result.ExitCode);
        string[] block = ProfileBlock(result.Stdout, "  - x_]0;t_:");
        Assert.Contains("      Model ID: m_id", block);
        Assert.Contains("      Provider Endpoint: https://e.test/_v1", block);
        // DW-145: ${K} followed by a line ending is not a pure reference, so it prints [redacted].
        Assert.Contains("      Provider ApiKey: [redacted]", block);
        Assert.Contains("      Protocol: Chat-Completions", block);
        Assert.Contains("      Protocol: _", ProfileBlock(result.Stdout, "  - vt-protocol:"));
        Assert.Contains("      Reasoning Effort: h_", block);
        Assert.Contains("      Prompt Variant: v_", block);
        string extras = Assert.Single(block, line => line.StartsWith("      Extras: ", StringComparison.Ordinal));
        Assert.Contains("k_=v_", extras);
        Assert.Contains("n={a_=[b_]}", extras);
        Assert.Contains("api_key_=[redacted]", extras);
        Assert.DoesNotContain("=s_", extras);
        AssertSafeLines(result.Stdout);
    }

    // DW-145: a ${NAME} reference followed by a line ending is not a pure reference, so the listing redacts it, both as
    // the API key and as a secret-key extras value; a value that is exactly ${NAME} is still shown.
    [Fact]
    public void Program_ProfilesCommand_RedactsEnvReferenceFollowedByLineEnding()
    {
        // File text: \n is a JSON escape for a line feed.
        var result = RunInProject("""
            {
                "profiles": {
                    "nl": {
                        "modelId": "nl-model",
                        "apiKey": "${FOO}\n",
                        "extras": { "header:X": "${BAR}\n", "token": "${BAZ}" }
                    }
                }
            }
            """, ["profiles"], out _);

        Assert.Equal(0, result.ExitCode);
        string[] block = ProfileBlock(result.Stdout, "  - nl:");
        Assert.Contains("      Provider ApiKey: [redacted]", block);
        string extras = Assert.Single(block, line => line.StartsWith("      Extras: ", StringComparison.Ordinal));
        Assert.Contains("header:X=[redacted]", extras);
        Assert.Contains("token=${BAZ}", extras);
        Assert.DoesNotContain("${FOO}", result.Stdout);
        Assert.DoesNotContain("${BAR}", result.Stdout);
    }

    // DW-142: the listing labels a profile name for output only; the loaded settings keep the stored name.
    [Fact]
    public void PrintProfiles_EscapedProfileName_LabelsOutputAndKeepsStoredName()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cli_test_stored_" + Guid.NewGuid().ToString("N"));
        string codeNinjaDir = Path.Combine(tempDir, ".codeninja");
        Directory.CreateDirectory(codeNinjaDir);

        var originalOut = Console.Out;
        using var sw = new StringWriter();

        try
        {
            File.WriteAllText(Path.Combine(codeNinjaDir, "settings.json"), EscapedProfileSettings);
            var settings = SettingsLoader.Load(tempDir);

            Console.SetOut(sw);
            CommandLineBuilder.PrintProfiles(settings);
            Console.SetOut(originalOut);

            Assert.Contains("  - x_]0;t_:", Lines(sw.ToString()));
            Assert.Contains("x\u001b]0;t\u0007", settings.Profiles!.Keys);
        }
        finally
        {
            Console.SetOut(originalOut);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    // The Sampling line holds only culture-formatted numbers and is not labelled: some cultures, such as he, ar and
    // fa, put a format mark (for example U+200E, U+200F or U+061C) in a negative sign, which a label would print as
    // '_'. The test needs he-IL culture data (ICU), and it guards the line only where that culture's negative sign
    // carries a format mark; the expected line is computed under the same culture.
    [Fact]
    public void Program_ProfilesCommand_KeepsCultureFormattedSamplingLine()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("he-IL");
            string expected = "      Sampling: Temperature=" + (-0.5).ToString();

            var result = RunInProject(
                """{"profiles":{"neg":{"modelId":"neg-model","sampling":{"temperature":-0.5}}}}""",
                ["profiles"], out _);

            Assert.Equal(0, result.ExitCode);
            Assert.Contains(expected, ProfileBlock(result.Stdout, "  - neg:"));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    // DW-143: the one-shot startup line on stderr labels the project root (ESC and RLO in the directory name).
    [Fact]
    public void Program_OneShotStartupLine_LabelsProjectRoot()
    {
        var result = RunInProject("""{"defaultProfile":"missing"}""", ["--prompt", "hi"], out string projectRoot,
            projectDirName: "r\u001bs\u202et");

        Assert.Equal(2, result.ExitCode);
        string labelledRoot = Path.Combine(Path.GetDirectoryName(projectRoot)!, "r_s_t");
        Assert.Contains("CodeNinja initialized for repository: " + labelledRoot, Lines(result.Stderr));
        Assert.Contains("Profile 'missing' not found in settings.", result.Stderr);
        AssertSafeLines(result.Stderr);
    }

    // DW-143: the interactive startup line on stdout labels the project root (ESC and RLO in the directory name).
    [Fact]
    public void Program_InteractiveStartupLine_LabelsProjectRoot()
    {
        var result = RunInProject("""{"defaultProfile":"missing"}""", [], out string projectRoot,
            typedLines: [], projectDirName: "r\u001bs\u202et");

        Assert.Equal(2, result.ExitCode);
        string labelledRoot = Path.Combine(Path.GetDirectoryName(projectRoot)!, "r_s_t");
        Assert.Contains("CodeNinja initialized for repository: " + labelledRoot, Lines(result.Stdout));
        Assert.Contains("Profile 'missing' not found in settings.", result.Stderr);
        AssertSafeLines(result.Stdout);
        AssertSafeLines(result.Stderr);
    }

    // A project profile keyed "Kimi K3" whose apiKey references unsetVar; it replaces the built-in of that name.
    private static string KimiK3WithUnsetKeySettings(string unsetVar, string? defaultProfile = null)
    {
        string defaultLine = defaultProfile == null ? string.Empty : $"\"defaultProfile\": \"{defaultProfile}\",";
        return $$"""
            {
                {{defaultLine}}
                "profiles": { "Kimi K3": { "modelId": "kimi-k3", "apiKey": "${{{unsetVar}}}" } }
            }
            """;
    }

    // DW-160: --profile in a different case than its settings key names the key in the unset-variable error.
    [Fact]
    public void Program_ProfileOptionInDifferentCaseWithUnsetVariable_NamesSettingsKey()
    {
        string unsetVar = "UNSET_VAR_CLI_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVar, null);

        var result = RunInProject(KimiK3WithUnsetKeySettings(unsetVar), ["--profile", "kimi k3", "--prompt", "hi"], out _);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"Environment variable '{unsetVar}' referenced in profile 'Kimi K3' is not set.", result.Stderr);
        Assert.DoesNotContain("'kimi k3'", result.Stderr);
    }

    // DW-177: a project profile keyed in a different case than the built-in it replaces is named with the project's
    // spelling, not the built-in's.
    [Fact]
    public void Program_ProjectProfileInDifferentCaseThanBuiltIn_NamesProjectSpelling()
    {
        string unsetVar = "UNSET_VAR_CLI_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVar, null);
        string settingsJson = KimiK3WithUnsetKeySettings(unsetVar).Replace("\"Kimi K3\"", "\"KIMI K3\"");

        var result = RunInProject(settingsJson, ["--profile", "kimi k3", "--prompt", "hi"], out _);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"Environment variable '{unsetVar}' referenced in profile 'KIMI K3' is not set.", result.Stderr);
        Assert.DoesNotContain("'Kimi K3'", result.Stderr);
        Assert.DoesNotContain("'kimi k3'", result.Stderr);
    }

    // DW-177: the listing shows a case-only project override once, under the project's spelling.
    [Fact]
    public void Program_ListProfiles_ProjectProfileInDifferentCaseThanBuiltIn_ListsProjectSpellingOnce()
    {
        string settingsJson = """{ "profiles": { "KIMI K3": { "modelId": "project-kimi" } } }""";

        var result = RunInProject(settingsJson, ["--list-profiles"], out _);

        Assert.Equal(0, result.ExitCode);
        var lines = Lines(result.Stdout);
        Assert.Single(lines, line => line == "  - KIMI K3:");
        Assert.DoesNotContain("  - Kimi K3:", lines);
        Assert.Contains("      Model ID: project-kimi", lines);
    }

    // DW-192: one file with two profile names that differ only in case is a settings error, not a silent last-wins.
    [Fact]
    public void Program_ListProfiles_CaseOnlyDuplicateProfilesInOneFile_ExitsWithSettingsError()
    {
        string settingsJson =
            """{ "profiles": { "Kimi K3": { "modelId": "first" }, "KIMI K3": { "modelId": "second" } } }""";

        var result = RunInProject(settingsJson, ["--list-profiles"], out string projectRoot);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(Path.Combine(projectRoot, ".codeninja", "settings.json"), result.Stderr);
        Assert.Contains("Profile name 'KIMI K3' differs only in letter case from 'Kimi K3'", result.Stderr);
    }

    // DW-160: a defaultProfile in a different case than its settings key names the key in the unset-variable error,
    // on the one-shot and the interactive startup path.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Program_DefaultProfileInDifferentCaseWithUnsetVariable_NamesSettingsKey(bool interactive)
    {
        string unsetVar = "UNSET_VAR_CLI_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVar, null);
        string settingsJson = KimiK3WithUnsetKeySettings(unsetVar, defaultProfile: "kimi k3");

        var result = interactive
            ? RunInProject(settingsJson, [], out _, typedLines: [])
            : RunInProject(settingsJson, ["--prompt", "hi"], out _);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"Environment variable '{unsetVar}' referenced in profile 'Kimi K3' is not set.", result.Stderr);
        Assert.DoesNotContain("'kimi k3'", result.Stderr);
    }
}
