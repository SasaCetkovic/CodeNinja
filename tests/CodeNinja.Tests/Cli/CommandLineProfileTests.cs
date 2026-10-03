using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Config;
using Xunit;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public class CommandLineProfileTests
{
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
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", null);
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
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", null);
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
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", null);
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
    private static ProgramHarness.Result RunPromptInProject(string settingsJson)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cli_test_label_" + Guid.NewGuid().ToString("N"));
        string codeNinjaDir = Path.Combine(tempDir, ".codeninja");
        Directory.CreateDirectory(codeNinjaDir);
        var originalCheckerFactory = Program.EnvironmentCheckerFactoryOverride;

        try
        {
            File.WriteAllText(Path.Combine(codeNinjaDir, "settings.json"), settingsJson);
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", tempDir);
            Program.EnvironmentCheckerFactoryOverride = () => new EnvironmentChecker(
                processRunner: new AllPresentProcessRunner(),
                isWindows: () => false,
                isMacOS: () => false);
            return ProgramHarness.Run(["--prompt", "hi"],
                clientFactory: _ => throw new InvalidOperationException("no network in test"));
        }
        finally
        {
            Program.EnvironmentCheckerFactoryOverride = originalCheckerFactory;
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", null);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    private static void AssertSafeStderrLines(string stderr)
    {
        foreach (string line in stderr.Split('\n'))
        {
            McpSettingsTests.AssertSafeLabelText(line.TrimEnd('\r'));
        }
    }

    // DW-139: a lone surrogate in a profile's extras is a settings error at load, before any request.
    [Fact]
    public void Program_ExtrasWithLoneSurrogateValue_ExitsWithCode2AndNamesItsKey()
    {
        // File text: \ud800 is a JSON escape for an unpaired high surrogate.
        var result = RunPromptInProject("""{"profiles":{"p":{"extras":{"x":"\ud800"}}}}""");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("(key 'profiles.p.extras.x')", result.Stderr);
        AssertSafeStderrLines(result.Stderr);
    }

    // DW-138: a defaultProfile with terminal escapes is labelled in the not-found error.
    [Fact]
    public void Program_UnknownDefaultProfileWithEscapes_ExitsWithCode2AndLabelsName()
    {
        // File text: \u001b and \u0007 are JSON escapes for ESC and BEL.
        var result = RunPromptInProject("""{"defaultProfile":"x\u001b]0;t\u0007"}""");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Profile 'x_]0;t_' not found in settings.", result.Stderr);
        AssertSafeStderrLines(result.Stderr);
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
        AssertSafeStderrLines(result.Stderr);
    }

    [Fact]
    public void Program_ProfilesCommand_RedactsLiteralSecretsAndKeepsEnvReferences()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cli_test_redact_" + Guid.NewGuid().ToString("N"));
        string codeNinjaDir = Path.Combine(tempDir, ".codeninja");
        Directory.CreateDirectory(codeNinjaDir);

        var originalOut = Console.Out;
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
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", null);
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
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void Program_ProfilesCommand_ProfileWithoutKeyPrintsEmptyApiKey()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cli_test_nokey_" + Guid.NewGuid().ToString("N"));
        string codeNinjaDir = Path.Combine(tempDir, ".codeninja");
        Directory.CreateDirectory(codeNinjaDir);

        var originalOut = Console.Out;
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

            string noKeyBlock = output[output.IndexOf("no-key:", StringComparison.Ordinal)..];
            Assert.Contains("Provider ApiKey: " + Environment.NewLine, noKeyBlock);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", null);
            Console.SetOut(originalOut);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }
}
