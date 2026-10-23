using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// DW-249: <see cref="ExecutablePaths"/> over a fake PATH in a temp folder. Only the fully qualified PATH folders are
/// searched: a copy in any other folder, or in one PATH names relatively, is never found, and on Windows bash is Git for
/// Windows' and never WSL's. The Windows policy cases use forward-slash folders and <c>.exe</c> names, so they run on every
/// OS. That a copy in the current directory (the project root) never runs is the e2e <c>PlantedExecutablesTests</c>.
/// </summary>
public sealed class ExecutablePathsTests : IDisposable
{
    private static readonly string[] _exe = [".exe"];

    private readonly string _root = Directory.CreateTempSubdirectory("cn-exe-paths-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary><paramref name="relative"/> under the temp root, written with forward slashes.</summary>
    private string At(string relative) => _root + "/" + relative;

    /// <summary>An executable file at <paramref name="relative"/>; returns its path.</summary>
    private string Plant(string relative)
    {
        string path = At(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static string PathOf(params string[] folders) => string.Join(Path.PathSeparator, folders);

    private static ExecutablePaths.Lookup Unix(string? path) => new(path, [], WindowsBash: false, SystemRoot: null);

    private ExecutablePaths.Lookup Windows(string? path) => new(path, _exe, WindowsBash: true, SystemRoot: At("Windows"));

    private static void AssertSamePath(string expected, string? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(Path.GetFullPath(expected), Path.GetFullPath(actual));
    }

    [Theory]
    [InlineData(ExecutablePaths.Git)]
    [InlineData(ExecutablePaths.Bash)]
    [InlineData(ExecutablePaths.Ripgrep)]
    [InlineData(ExecutablePaths.Pwsh)]
    public void OnlyPathFolders_AreSearched_SoACopyElsewhere_IsNeverFound(string name)
    {
        Plant("elsewhere/" + name);
        string onPath = Plant("bin/" + name);

        AssertSamePath(onPath, ExecutablePaths.Resolve(name, Unix(At("bin"))));
    }

    [Fact]
    public void AProgramInNoPathFolder_IsNotFound_AndNeverFallsBackToItsBareName()
    {
        Plant("elsewhere/git");
        Directory.CreateDirectory(At("bin"));

        Assert.Null(ExecutablePaths.Resolve(ExecutablePaths.Git, Unix(At("bin"))));
        Assert.Null(ExecutablePaths.Resolve(ExecutablePaths.Git, Unix(null)));
    }

    [Fact]
    public void ARelativePathEntry_IsSkipped()
    {
        Plant("elsewhere/git");
        string onPath = Plant("bin/git");
        string relative = Path.GetRelativePath(Environment.CurrentDirectory, At("elsewhere"));

        Assert.False(Path.IsPathFullyQualified(relative));
        Assert.Null(ExecutablePaths.Resolve(ExecutablePaths.Git, Unix(PathOf(".", relative))));
        AssertSamePath(onPath, ExecutablePaths.Resolve(ExecutablePaths.Git, Unix(PathOf(".", relative, At("bin")))));
    }

    [Fact]
    public void Find_ResolvesOnlyItsFourNames_ToAFullPathOnce()
    {
        Assert.Throws<ArgumentException>(() => ExecutablePaths.Find("python3"));
        Assert.Throws<ArgumentException>(() => ExecutablePaths.Require("git.exe"));

        // This machine's git, which the test run needs anyway.
        string? git = ExecutablePaths.Find(ExecutablePaths.Git);
        Assert.NotNull(git);
        Assert.True(Path.IsPathFullyQualified(git), git);
        Assert.Same(git, ExecutablePaths.Find(ExecutablePaths.Git));
        Assert.Equal(git, ExecutablePaths.Require(ExecutablePaths.Git));
    }

    [Fact]
    public void Windows_GitsCmdFolderOnPath_WithSystem32Earlier_GivesGitForWindowsBash()
    {
        Plant("Windows/System32/bash.exe");
        Plant("Program Files/Git/cmd/git.exe");
        string gitBash = Plant("Program Files/Git/bin/bash.exe");

        var lookup = Windows(PathOf(At("Windows/System32"), At("Program Files/Git/cmd")));

        AssertSamePath(gitBash, ExecutablePaths.Resolve(ExecutablePaths.Bash, lookup));
    }

    [Theory]
    [InlineData("Git/bin")]
    [InlineData("Git/mingw64/bin")]
    [InlineData("Git/MINGW32/bin")]
    [InlineData("Git/clangarm64/bin")]
    public void Windows_GitInItsBinOrAMingwBinFolder_GivesTheBashInTheGitRootsBin(string gitFolder)
    {
        Plant(gitFolder + "/git.exe");
        string gitBash = Plant("Git/bin/bash.exe");

        AssertSamePath(gitBash, ExecutablePaths.Resolve(ExecutablePaths.Bash, Windows(At(gitFolder))));
    }

    [Fact]
    public void Windows_TheGitRootComesFromTheGitItIsGiven()
    {
        Plant("Program Files/Git/cmd/git.exe");
        Plant("Program Files/Git/bin/bash.exe");
        string otherGit = Plant("Other/cmd/git.exe");
        string otherBash = Plant("Other/bin/bash.exe");

        var lookup = Windows(At("Program Files/Git/cmd"));

        AssertSamePath(otherBash, ExecutablePaths.Resolve(ExecutablePaths.Bash, lookup, () => otherGit));
    }

    [Theory]
    [InlineData("Windows/System32")]
    [InlineData("WINDOWS/system32")]
    [InlineData("Users/u/AppData/Local/Microsoft/WindowsApps")]
    [InlineData("Program Files/windowsapps/Wsl_1.0/bin")]
    public void Windows_OnlyWslsBashOnPath_IsNotFound(string wslFolder)
    {
        Plant(wslFolder + "/bash.exe");
        Plant("Windows/System32/bash.exe");

        var lookup = Windows(PathOf(At(wslFolder), At("Windows/System32")));

        Assert.Null(ExecutablePaths.Resolve(ExecutablePaths.Bash, lookup));
    }

    [Fact]
    public void Windows_AnotherBashOnPath_IsTheFallback_WithoutGit_OrWithoutABashInTheGitRoot()
    {
        Plant("Windows/System32/bash.exe");
        string msysBash = Plant("msys64/usr/bin/bash.exe");
        var withoutGit = Windows(PathOf(At("Windows/System32"), At("msys64/usr/bin")));

        AssertSamePath(msysBash, ExecutablePaths.Resolve(ExecutablePaths.Bash, withoutGit));

        Plant("PortableGit/cmd/git.exe");
        var withBashlessGit = Windows(PathOf(At("PortableGit/cmd"), At("Windows/System32"), At("msys64/usr/bin")));

        AssertSamePath(msysBash, ExecutablePaths.Resolve(ExecutablePaths.Bash, withBashlessGit));
    }

    [Fact]
    public void OutsideWindows_BashIsThePathsFirst_WhereverItIs()
    {
        string bash = Plant("Windows/System32/bash");
        Plant("Git/bin/bash");
        Plant("Git/cmd/git");

        AssertSamePath(bash, ExecutablePaths.Resolve(ExecutablePaths.Bash, Unix(PathOf(At("Windows/System32"), At("Git/cmd")))));
    }

    [Fact]
    public void TheLookup_OnWindows_HasPathextAndSystemRoot_ElseTheWindowsFolder_AndTheBashPolicy()
    {
        var variables = new Dictionary<string, string?>
        {
            ["PATH"] = "C:\\Git\\cmd;C:\\bin", ["PATHEXT"] = ".EXE; .CMD", ["SystemRoot"] = "D:\\Win"
        };

        var lookup = ExecutablePaths.Lookup.Current(isWindows: true, name => variables.GetValueOrDefault(name));

        Assert.Equal("C:\\Git\\cmd;C:\\bin", lookup.Path);
        Assert.Equal([".EXE", ".CMD"], lookup.Extensions);
        Assert.True(lookup.WindowsBash);
        Assert.Equal("D:\\Win", lookup.SystemRoot);

        variables.Remove("PATHEXT");
        variables["SystemRoot"] = "";
        lookup = ExecutablePaths.Lookup.Current(isWindows: true, name => variables.GetValueOrDefault(name));

        Assert.Equal([".COM", ".EXE", ".BAT", ".CMD"], lookup.Extensions);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.Windows), lookup.SystemRoot);
    }

    [Fact]
    public void TheLookup_ElsewhereIsPathOnly_WithoutExtensionsOrTheBashPolicy()
    {
        var variables = new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin:/bin", ["PATHEXT"] = ".EXE", ["SystemRoot"] = "C:\\Windows"
        };

        var lookup = ExecutablePaths.Lookup.Current(isWindows: false, name => variables.GetValueOrDefault(name));

        Assert.Equal("/usr/bin:/bin", lookup.Path);
        Assert.Empty(lookup.Extensions);
        Assert.False(lookup.WindowsBash);
        Assert.Null(lookup.SystemRoot);
    }
}
