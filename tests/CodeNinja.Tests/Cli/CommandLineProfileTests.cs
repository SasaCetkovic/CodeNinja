using CodeNinja.Config;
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
}
