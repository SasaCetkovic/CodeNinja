using CodeNinja.Config;
using CodeNinja.Tests.Session;

namespace CodeNinja.Tests.Config;

/// <summary>The PATH lookup over a temp folder: exact names, PATHEXT candidates, relative entries and execute bits.</summary>
public sealed class ExecutableSearchTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-exe-search-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private string Create(string name, bool executable = true)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, executable ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute : UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    [Fact]
    public void WithoutExtensions_TheExactNameIsFound()
    {
        string tool = Create("tool");

        Assert.Equal(tool, ExecutableSearch.FindOnPath("tool", _folder, []));
        Assert.Null(ExecutableSearch.FindOnPath("other", _folder, []));
    }

    [Fact]
    public void WithExtensions_OnlyNamePlusExtensionIsTried_SoTheExtensionlessShimIsSkipped()
    {
        Create("tsc");
        string cmd = Create("tsc.CMD");

        Assert.Equal(cmd, ExecutableSearch.FindOnPath("tsc", _folder, [".EXE", ".CMD"]));

        string exe = Create("tsc.EXE");
        Assert.Equal(exe, ExecutableSearch.FindOnPath("tsc", _folder, [".EXE", ".CMD"]));

        // A name that has an extension is tried as given.
        Assert.Equal(cmd, ExecutableSearch.FindOnPath("tsc.CMD", _folder, [".EXE", ".CMD"]));
    }

    [Fact]
    public void RelativePathEntries_AreSkipped()
    {
        Create("tool");
        string relative = Path.GetRelativePath(Environment.CurrentDirectory, _folder);

        Assert.False(Path.IsPathFullyQualified(relative));
        Assert.Null(ExecutableSearch.FindOnPath("tool", relative, []));
        Assert.NotNull(ExecutableSearch.FindOnPath("tool", relative + Path.PathSeparator + _folder, []));
    }

    [PlatformFact(Needs.Unix)]
    public void OnUnix_AFileWithoutAnExecuteBit_IsIgnored()
    {
        Create("tool", executable: false);

        Assert.Null(ExecutableSearch.FindOnPath("tool", _folder, []));
    }
}
