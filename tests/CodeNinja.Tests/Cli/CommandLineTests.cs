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

    [Fact]
    public void Program_NormalExecution_OnSupportedSystem_ExitsWithZero()
    {
        var originalOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            int exitCode = Program.Main(Array.Empty<string>());
            Assert.Equal(0, exitCode);
            string output = sw.ToString();
            Assert.Contains("CodeNinja initialized for repository", output);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }
}
