using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class ZshFactAttribute : FactAttribute
{
    public ZshFactAttribute(bool unixOnly = false)
    {
        if (unixOnly && OperatingSystem.IsWindows())
        {
            Skip = "The Windows child PID fixture requires a Bash coprocess";
        }
        else if (ExecutablePaths.Find(ExecutablePaths.Zsh) is null)
        {
            Skip = "zsh is not on PATH";
        }
    }
}

public sealed class ZshToolTests : IDisposable
{
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-zsh-").FullName);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task<string> Run(string command)
    {
        var args = new AIFunctionArguments { ["command"] = command, ["timeout"] = 10000 };
        return Assert.IsType<string>(await new ZshTool(_root, null).Create().InvokeAsync(args));
    }

    [ZshFact]
    public async Task NativeZsh_RunsWithoutUserStartupFiles_InProjectRoot_WithClosedStdin()
    {
        File.WriteAllText(Path.Combine(_root, "example.txt"), "contents");
        Assert.Equal("off\nexample.txt\nexit code: 0", await Run("print -r -- $options[rcs]; print -r -- *.txt(.); cat"));
        Assert.Equal("*.missing\nexit code: 0", await Run("print -r -- '*.missing'"));
        Assert.DoesNotContain("exit code: 0", await Run("print -r -- *.missing"));
    }

    [ZshFact]
    public async Task Pipeline_ReportsRightmostFailure_AndCapturesBothStreams()
    {
        var result = await Run("print -r -- out; print -u2 err; (exit 4) | (exit 7) | true");
        Assert.Contains("out\n", result);
        Assert.Contains("err\n", result);
        Assert.EndsWith("exit code: 7", result);
    }
}
