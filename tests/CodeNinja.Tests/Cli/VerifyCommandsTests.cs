using System.Diagnostics;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

public sealed class VerifyCommandsTests : IDisposable
{
    private const string _Summary = "codeninja-tests: passed=2 failed=0 skipped=1";
    private const string _JUnit = """
        <testsuites tests="2" failures="0"><testsuite name="sample" errors="0" skipped="1">
          <testcase name="one" classname="example" time="0.01"><system-out>diagnostic</system-out></testcase>
          <testcase name="two"><skipped message="not enabled"/></testcase>
        </testsuite></testsuites>
        """;
    private readonly VerifyRecipeSettings _recipe = new()
    {
        Inputs = ["src"], Outputs = ["out"], Build = ["compiler", "src/with spaces", "--mode=debug"], Test = ["runner", "check"], Reuse = true
    };
    private readonly string _base = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("verify-commands-").FullName);
    private readonly string _live;
    private readonly string _mirror;
    private readonly string _tools;
    private string _path;
    private string Executable(string name) => Path.Combine(_tools, OperatingSystem.IsWindows() ? name + ".exe" : name);
    private VerifyRecipeSettings ReportRecipe => _recipe with { Test = ["runner", "--junitxml", "{report}"] };

    public VerifyCommandsTests()
    {
        _live = Directory.CreateDirectory(Path.Combine(_base, "live")).FullName;
        _mirror = Directory.CreateDirectory(Path.Combine(_base, "mirror")).FullName;
        _tools = Directory.CreateDirectory(Path.Combine(_base, "tools")).FullName;
        _path = string.Join(Path.PathSeparator, ".", "relative", _live, _mirror, _tools);
        foreach (var name in new[] { "compiler", "runner" })
        {
            var file = Executable(name);
            File.WriteAllText(file, "original");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public void Dispose() => Directory.Delete(_base, true);

    private VerifyCommands Commands(Func<ProcessStartInfo, ProcessRunOptions, ProcessRunResult>? run = null, VerifyRecipeSettings? recipe = null, Func<string?>? searchPath = null, Func<string, string?>? environment = null) => new(_mirror, recipe ?? _recipe)
    {
        LiveRoot = _live,
        SearchPath = searchPath ?? (() => _path),
        EnvironmentValue = environment ?? (_ => null),
        Run = (start, options, _) => Task.FromResult(run?.Invoke(start, options) ?? throw new Exception("must not launch"))
    };

    private string AlternateTools()
    {
        var alternate = Directory.CreateDirectory(Path.Combine(_base, "alternate")).FullName;
        foreach (var name in new[] { "compiler", "runner" })
        {
            var original = Executable(name);
            var path = Path.Combine(alternate, Path.GetFileName(original));
            File.WriteAllText(path, "alternate");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, File.GetUnixFileMode(original));
        }
        return alternate;
    }

    private static ProcessRunResult Exit(string stdout = "", int code = 0) => new(code, stdout, "", false, false, false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Build_UsesOnlyFixedArgumentsAndAPrivateEnvironment(bool reuse)
    {
        string? home = null;
        var adapter = Commands((start, options) =>
        {
            Assert.False(start.UseShellExecute);
            Assert.Equal(_mirror, start.WorkingDirectory);
            Assert.Equal(Executable("compiler"), start.FileName);
            Assert.Equal(_recipe.Build.Skip(1), start.ArgumentList);
            Assert.Equal(TimeSpan.FromSeconds(600), options.Timeout);
            Assert.True(options.MergeOutput && options.ReportCancellation);
            Assert.Equal(8192, options.MaxCapturedChars);
            Assert.Equal(_tools, start.Environment["PATH"]);
            Assert.All(start.Environment.Keys, key => Assert.Contains(key, new[] { "HOME", "TMP", "TMPDIR", "TEMP", "PATH", "PYTHONDONTWRITEBYTECODE", "SystemRoot", "USERPROFILE", "APPDATA", "LOCALAPPDATA" }));
            home = start.Environment["HOME"];
            Assert.NotNull(home);
            Assert.Equal(home, start.Environment["TMPDIR"]);
            Assert.True(Directory.Exists(home));
            Assert.Null(ProjectPaths.TryRelative(_base, home));
            return Exit();
        }, _recipe with { Reuse = reuse, Environment = "isolated" });
        var result = await adapter.BuildAsync(default);
        Assert.True(result.Passed, result.Output);
        Assert.False(Directory.Exists(home));
    }

    [Fact]
    public async Task Development_InheritsOnlySelectedVariablesAndKeepsTempPrivate()
    {
        var home = Directory.CreateDirectory(Path.Combine(_base, "home")).FullName;
        var firstCache = Directory.CreateDirectory(Path.Combine(home, "cache1")).FullName;
        var secondCache = Directory.CreateDirectory(Path.Combine(home, "cache2")).FullName;
        var variables = new Dictionary<string, string>
        {
            ["HOME"] = home, ["CARGO_HOME"] = firstCache, ["RUSTUP_TOOLCHAIN"] = "stable",
            ["OPENAI_API_KEY"] = "not inherited", ["AWS_SECRET_ACCESS_KEY"] = "not inherited", ["NPM_TOKEN"] = "not inherited",
            ["PYTHONPATH"] = _live, ["LD_PRELOAD"] = "not inherited", ["TMPDIR"] = _live, ["JAVA_HOME"] = _mirror
        };
        var adapter = Commands((start, _) =>
        {
            Assert.Equal(home, start.Environment["HOME"]);
            Assert.Equal(firstCache, start.Environment["CARGO_HOME"]);
            Assert.Equal("stable", start.Environment["RUSTUP_TOOLCHAIN"]);
            Assert.Equal(_tools, start.Environment["PATH"]);
            Assert.True(Directory.Exists(start.Environment["TMPDIR"]));
            Assert.Null(ProjectPaths.TryRelative(_base, start.Environment["TMPDIR"]!));
            Assert.All(new[] { "OPENAI_API_KEY", "AWS_SECRET_ACCESS_KEY", "NPM_TOKEN", "PYTHONPATH", "LD_PRELOAD", "JAVA_HOME" },
                name => Assert.False(start.Environment.ContainsKey(name)));
            return Exit();
        }, environment: name => variables.GetValueOrDefault(name));
        var key = await adapter.IdentityAsync(default);
        Assert.NotNull(key);
        var executed = await adapter.BuildAsync(default);
        Assert.True(executed.Passed, executed.Output);
        variables["OPENAI_API_KEY"] = "changed";
        Assert.Equal(key, await adapter.IdentityAsync(default));
        variables["CARGO_HOME"] = secondCache;
        Assert.NotEqual(key, await adapter.IdentityAsync(default));
    }

    [Fact]
    public async Task Identity_CoversOnlyBuildArgvEffectivePathAndExecutableContentRatherThanTimestamps()
    {
        var adapter = Commands();
        var key = await adapter.IdentityAsync(default);
        Assert.NotNull(key);
        Assert.Equal(key, await Commands().IdentityAsync(default));
        Assert.Equal(key, await Commands(recipe: ReportRecipe with { FilterArgs = ["--select", "{filter}"] }).IdentityAsync(default));
        Assert.Equal(key, await Commands(recipe: _recipe with { Test = ["./out/runner"] }).IdentityAsync(default));
        Assert.NotEqual(key, await Commands(recipe: _recipe with { Build = ["compiler", "src/with", "spaces", "--mode=debug"] }).IdentityAsync(default));
        var file = Executable("compiler");
        var stamp = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "modified");
        File.SetLastWriteTimeUtc(file, stamp);
        Assert.NotEqual(key, await adapter.IdentityAsync(default));
        File.WriteAllText(file, "original");
        Assert.Equal(key, await adapter.IdentityAsync(default));
        File.Delete(Executable("runner"));
        Assert.Equal(key, await adapter.IdentityAsync(default));
        _path = _tools;
        Assert.Equal(key, await adapter.IdentityAsync(default));
        _path += Path.PathSeparator + Directory.CreateDirectory(Path.Combine(_base, "other")).FullName;
        Assert.NotEqual(key, await adapter.IdentityAsync(default));
        Assert.Null(await Commands(recipe: _recipe with { Reuse = false }).IdentityAsync(default));
    }

    [Fact]
    public async Task HardLinkedInstalledExecutableLaunchesAndContentChangesInvalidateIdentity()
    {
        var compiler = Executable("compiler");
        var alias = Executable("rustup");
        File.Move(compiler, alias);
        File.CreateHardLink(compiler, alias);

        var launches = 0;
        var adapter = Commands((start, _) =>
        {
            Assert.Equal(compiler, start.FileName);
            launches++;
            return Exit();
        });
        var key = await adapter.IdentityAsync(default);
        Assert.NotNull(key);
        var built = await adapter.BuildAsync(default);
        Assert.True(built.Passed, built.Output);
        Assert.Equal(1, launches);

        var stamp = File.GetLastWriteTimeUtc(compiler);
        File.WriteAllText(alias, "modified");
        File.SetLastWriteTimeUtc(alias, stamp);
        var stale = await adapter.BuildAsync(default);
        Assert.False(stale.Passed);
        Assert.Contains("identity changed before launch", stale.Output);
        Assert.Equal(1, launches);
        var changed = await adapter.IdentityAsync(default);
        Assert.NotNull(changed);
        Assert.NotEqual(key, changed);
    }

    [Fact]
    public async Task HardLinkedSnapshotExecutableRemainsUnsafeForInspectionAndReads()
    {
        var installed = Executable("compiler");
        var name = Path.GetFileName(installed);
        var snapshot = Path.Combine(_mirror, name);
        File.Copy(installed, snapshot);
        var node = Assert.IsType<TurnNode>(TurnNode.Inspect(snapshot));
        Assert.True(node.Regular);
        File.CreateHardLink(Executable("outside"), snapshot);

        Assert.True(TurnNode.Inspect(snapshot) is { Regular: false });
        Assert.Throws<IOException>(() =>
        {
            using var handle = VerifyInputHandles.Open(_mirror, name, node);
        });
        var adapter = Commands(recipe: _recipe with { Build = ["./" + name] });
        Assert.Null(await adapter.IdentityAsync(default));
        var build = await adapter.BuildAsync(default);
        Assert.False(build.Passed);
        Assert.Contains("unverifiable executable", build.Output);
    }

    [Fact]
    public async Task Identity_SamplesPathOnce()
    {
        var expected = await Commands(searchPath: () => _tools).IdentityAsync(default);
        var alternate = AlternateTools();
        var samples = 0;
        var adapter = Commands(searchPath: () => ++samples == 1 ? _tools : alternate);
        Assert.NotNull(expected);
        Assert.Equal(expected, await adapter.IdentityAsync(default));
        Assert.Equal(1, samples);
    }

    [Fact]
    public async Task Identity_CoversExecutableMode()
    {
        var adapter = Commands();
        var previous = await adapter.IdentityAsync(default);
        var tool = Executable("compiler");
        if (OperatingSystem.IsWindows()) File.SetAttributes(tool, File.GetAttributes(tool) | FileAttributes.Hidden);
        else File.SetUnixFileMode(tool, File.GetUnixFileMode(tool) | UnixFileMode.GroupExecute);
        var changed = await adapter.IdentityAsync(default);
        Assert.NotNull(previous);
        Assert.NotNull(changed);
        Assert.NotEqual(previous, changed);
    }

    [Fact]
    public async Task Build_RejectsAnAbaPathSwitchBeforeLaunch()
    {
        var alternate = AlternateTools();
        var samples = 0;
        var adapter = Commands(searchPath: () => ++samples == 2 ? alternate : _tools);
        var key = await adapter.IdentityAsync(default);
        Assert.NotNull(key);
        var result = await adapter.BuildAsync(default);
        Assert.False(result.Passed);
        Assert.False(result.BuildFailed);
        Assert.Contains("identity changed before launch", result.Output);
        Assert.Equal(key, await adapter.IdentityAsync(default));
    }

    [Fact]
    public async Task Build_LaunchesTheProvenExecutableAndEnvironmentAndChecksPostIdentity()
    {
        var alternate = AlternateTools();
        var launched = false;
        var adapter = Commands((start, _) =>
        {
            Assert.Equal(Executable("compiler"), start.FileName);
            Assert.Equal(_tools, start.Environment["PATH"]);
            launched = true;
            return Exit();
        }, searchPath: () => launched ? alternate : _tools);
        Assert.NotNull(await adapter.IdentityAsync(default));
        var result = await adapter.BuildAsync(default);
        Assert.True(launched);
        Assert.False(result.Passed);
        Assert.False(result.BuildFailed);
        Assert.Contains("identity changed during execution", result.Output);
    }

    [Fact]
    public async Task RefusesFiltersMissingCommandsAndExecutablePathsBeforeLaunch()
    {
        Assert.False((await Commands().TestAsync("", default)).Passed);
        Assert.False((await Commands(recipe: _recipe with { Test = null }).TestAsync(null, default)).Passed);
        Assert.False((await Commands(recipe: _recipe with { Build = [Executable("compiler")] }).BuildAsync(default)).Passed);
        _path = _live;
        Assert.False((await Commands().BuildAsync(default)).Passed);
    }

    [Fact]
    public async Task ExplicitProjectToolsRunOnlyFromTheSnapshotAndCanBeBuildArtifacts()
    {
        var name = Path.GetFileName(Executable("check"));
        var local = Path.Combine(_mirror, "tools", name);
        var output = Path.Combine(_mirror, "out", name);
        var recipe = _recipe with { Build = ["tools/" + name], Test = ["./out/" + name] };
        Directory.CreateDirectory(Path.Combine(_live, "tools"));
        File.Copy(Executable("compiler"), Path.Combine(_live, "tools", name));
        File.Copy(Executable("compiler"), Executable("check"));
        var missing = await Commands(recipe: recipe).BuildAsync(default);
        Assert.False(missing.Passed);
        Assert.Contains("configured tool path", missing.Output);

        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.Copy(Executable("compiler"), local);
        var adapter = Commands((start, _) =>
        {
            Assert.Equal(_mirror, start.WorkingDirectory);
            if (start.FileName == output) return Exit(_Summary);
            Assert.Equal(local, start.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.Copy(local, output);
            return Exit();
        }, recipe);
        var key = await adapter.IdentityAsync(default);
        Assert.NotNull(key);
        var build = await adapter.BuildAsync(default);
        Assert.True(build.Passed, build.Output);
        var test = await adapter.TestAsync(null, default);
        Assert.True(test.Passed, test.Output);
        Assert.Equal(key, await adapter.IdentityAsync(default));
    }

    [SymlinkFact]
    public async Task ExplicitProjectToolsRejectSymlinkEscapes()
    {
        var name = Path.GetFileName(Executable("compiler"));
        File.CreateSymbolicLink(Path.Combine(_mirror, name), Executable("compiler"));
        var adapter = Commands(recipe: _recipe with { Build = ["./" + name] });
        Assert.Null(await adapter.IdentityAsync(default));
        Assert.False((await adapter.BuildAsync(default)).Passed);
    }

    [SymlinkFact]
    public async Task DevelopmentPreservesExplicitAndActivatedVenvAliases()
    {
        var venv = Path.Combine(_live, ".venv");
        var binName = OperatingSystem.IsWindows() ? "Scripts" : "bin";
        var bin = Directory.CreateDirectory(Path.Combine(venv, binName)).FullName;
        var python = Executable("python");
        File.Copy(Executable("compiler"), python);
        var name = Path.GetFileName(python);
        var alias = Path.Combine(bin, name);
        File.CreateSymbolicLink(alias, python);
        foreach (var command in new[] { name, $".venv/{binName}/{name}" })
        {
            var adapter = Commands((start, _) =>
            {
                Assert.Equal(alias, start.FileName);
                Assert.Equal(venv, start.Environment["VIRTUAL_ENV"]);
                Assert.Equal(bin, start.Environment["PATH"]!.Split(Path.PathSeparator)[0]);
                Assert.False(Directory.Exists(Path.Combine(_mirror, ".venv")));
                return Exit(_Summary);
            }, _recipe with { Test = [command] }, environment: key => command == name && key == "VIRTUAL_ENV" ? venv : null);
            var result = await adapter.TestAsync(null, default);
            Assert.True(result.Passed, result.Output);
        }
        var isolated = await Commands(recipe: _recipe with { Environment = "isolated", Test = [$".venv/{binName}/{name}"] })
            .TestAsync(null, default);
        Assert.False(isolated.Passed);
    }

    [Fact]
    public async Task DevelopmentPrefersProjectBinForBareCommandsAndExplicitVenvForItsChildren()
    {
        var node = Directory.CreateDirectory(Path.Combine(_live, "node_modules", ".bin")).FullName;
        var venv = Path.Combine(_live, "venv");
        var folder = OperatingSystem.IsWindows() ? "Scripts" : "bin";
        var bin = Directory.CreateDirectory(Path.Combine(venv, folder)).FullName;
        var name = Path.GetFileName(Executable("compiler"));
        foreach (var target in new[] { node, bin }) File.Copy(Executable("compiler"), Path.Combine(target, name));
        foreach (var explicitVenv in new[] { false, true })
        {
            var expected = explicitVenv ? bin : node;
            var build = _recipe.Build.ToArray();
            if (explicitVenv) build[0] = $"./venv/{folder}/{name}";
            var adapter = Commands((start, _) =>
            {
                Assert.Equal(Path.Combine(expected, name), start.FileName);
                Assert.Equal(expected, start.Environment["PATH"]!.Split(Path.PathSeparator)[0]);
                Assert.Equal(build.Skip(1), start.ArgumentList);
                if (explicitVenv) Assert.Equal(venv, start.Environment["VIRTUAL_ENV"]);
                return Exit();
            }, _recipe with { Build = build });
            Assert.NotNull(await adapter.IdentityAsync(default));
            var result = await adapter.BuildAsync(default);
            Assert.True(result.Passed, result.Output);
        }
    }

    [Theory]
    [InlineData("node_modules/.package-lock.json")]
    [InlineData("node_modules/.modules.yaml")]
    [InlineData(".venv/pyvenv.cfg")]
    [InlineData("RECORD")]
    public async Task Identity_TracksOptionalProjectInstallMetadata(string relative)
    {
        var folder = OperatingSystem.IsWindows() ? "Scripts" : "bin";
        var bin = Directory.CreateDirectory(Path.Combine(_live, ".venv", folder)).FullName;
        var name = Path.GetFileName(Executable("compiler"));
        File.Copy(Executable("compiler"), Path.Combine(bin, name));
        var adapter = Commands(recipe: _recipe with { Build = [$".venv/{folder}/{name}"] });
        var lib = OperatingSystem.IsWindows() ? "Lib" : "lib/python3.13";
        var file = Path.Combine(_live, relative == "RECORD" ? $".venv/{lib}/site-packages/widget-1.dist-info/RECORD" : relative);
        var before = await adapter.IdentityAsync(default);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var missing = await adapter.IdentityAsync(default);
        Assert.NotNull(missing);
        if (relative == "RECORD") Assert.NotEqual(before, missing);
        File.WriteAllText(file, "original");
        var key = await adapter.IdentityAsync(default);
        Assert.NotNull(key);
        Assert.NotEqual(missing, key);
        var stamp = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "modified");
        File.SetLastWriteTimeUtc(file, stamp);
        var changed = await adapter.IdentityAsync(default);
        Assert.NotNull(changed);
        Assert.NotEqual(key, changed);
        File.Delete(file);
        Assert.Equal(missing, await adapter.IdentityAsync(default));
    }

    [SymlinkFact]
    public async Task Identity_DoesNotFollowLinkedPackageMetadata()
    {
        var modules = Directory.CreateDirectory(Path.Combine(_live, "node_modules")).FullName;
        var target = Path.Combine(_base, "outside");
        File.WriteAllText(target, "original");
        File.CreateSymbolicLink(Path.Combine(modules, ".package-lock.json"), target);
        var adapter = Commands();
        var key = await adapter.IdentityAsync(default);
        Assert.NotNull(key);
        File.WriteAllText(target, "changed");
        Assert.Equal(key, await adapter.IdentityAsync(default));
    }

    [SymlinkFact]
    public async Task DevelopmentSupportsNpmAliasesButRejectsTheirEscapeFromNodeModules()
    {
        var modules = Path.Combine(_live, "node_modules");
        var bin = Directory.CreateDirectory(Path.Combine(modules, ".bin")).FullName;
        var package = Directory.CreateDirectory(Path.Combine(modules, "typescript")).FullName;
        var name = Path.GetFileName(Executable("tsc"));
        var alias = Path.Combine(bin, name);
        File.Copy(Executable("compiler"), Path.Combine(package, name));
        File.CreateSymbolicLink(alias, "../typescript/" + name);
        var recipe = _recipe with { Test = ["node_modules/.bin/" + name] };
        var adapter = Commands((start, _) =>
        {
            Assert.Equal(alias, start.FileName);
            Assert.Contains(bin, start.Environment["PATH"]!.Split(Path.PathSeparator));
            Assert.Equal(modules, start.Environment["NODE_PATH"]);
            return Exit(_Summary);
        }, recipe);
        var result = await adapter.TestAsync(null, default);
        Assert.True(result.Passed, result.Output);
        File.Delete(alias);
        File.CreateSymbolicLink(alias, Executable("compiler"));
        Assert.False((await Commands(recipe: recipe).TestAsync(null, default)).Passed);
    }

    [SymlinkFact]
    public async Task Identity_FollowsToolSymlinksButNeverResolvesIntoCheckout()
    {
        var file = Executable("compiler");
        File.Move(file, file + ".bin");
        File.CreateSymbolicLink(file, file + ".bin");
        var adapter = Commands((start, _) =>
        {
            Assert.Equal(file, start.FileName);
            return Exit();
        });
        Assert.NotNull(await adapter.IdentityAsync(default));
        Assert.True((await adapter.BuildAsync(default)).Passed);
        File.Delete(file);
        var liveFile = Path.Combine(_live, "compiler");
        File.Move(file + ".bin", liveFile);
        File.CreateSymbolicLink(file, liveFile);
        Assert.Null(await Commands().IdentityAsync(default));
        Assert.False((await Commands().BuildAsync(default)).Passed);
    }

    [Theory]
    [InlineData(_Summary, 0, true)]
    [InlineData("log\n" + _Summary + "\r\n", 0, true)]
    [InlineData(_Summary, 1, false)]
    [InlineData("", 0, false)]
    [InlineData(_Summary + "\n\n", 0, false)]
    [InlineData(_Summary + "\nmore log", 0, false)]
    [InlineData(" " + _Summary, 0, false)]
    [InlineData(_Summary + " ", 0, false)]
    [InlineData("codeninja-tests: passed=0 failed=0 skipped=1", 0, false)]
    [InlineData("codeninja-tests: passed=1 failed=1 skipped=0", 0, false)]
    [InlineData("codeninja-tests: passed=1 failed=-1 skipped=0", 0, false)]
    [InlineData("codeninja-tests: passed=2147483648 failed=0 skipped=0", 0, false)]
    public async Task Summary_RequiresExactLastStdoutLineAndCleanExit(string stdout, int code, bool passed)
    {
        var result = await Commands((_, options) =>
        {
            Assert.False(options.MergeOutput);
            Assert.Null(options.OnStdoutLine);
            return Exit(stdout, code) with { StandardError = _Summary };
        }).TestAsync(null, default);
        Assert.Equal(passed, result.Passed);
        if (passed) Assert.Equal("2 passed, 0 failed, 1 skipped", result.Output);
    }

    [Fact]
    public async Task Summary_CanUseAnIntactTailButNotAHeadTailSplice()
    {
        var result = await Commands((_, options) => Exit(new string('x', options.MaxCapturedChars - _Summary.Length - 1) + "\n" + _Summary) with { StdoutCapped = true }).TestAsync(null, default);
        Assert.True(result.Passed, result.Output);
        result = await Commands((_, options) => Exit(new string('x', options.MaxCapturedChars - options.TailChars - 1) + "\n" + _Summary) with { StdoutCapped = true }).TestAsync(null, default);
        Assert.False(result.Passed);
    }

    [Fact]
    public async Task FilterIsOneArgAndAppendedAfterExistingArgsAndReport()
    {
        const string filter = "upper and (small or focused)";
        var calls = 0;
        var adapter = Commands((start, _) =>
        {
            Assert.False(start.UseShellExecute);
            Assert.Equal("--junitxml", start.ArgumentList[0]);
            Assert.Equal("junit.xml", Path.GetFileName(start.ArgumentList[1]));
            if (calls++ == 0) Assert.Equal(["--select", filter], start.ArgumentList.Skip(2).ToArray());
            else Assert.Equal(2, start.ArgumentList.Count);
            File.WriteAllText(start.ArgumentList[1], _JUnit);
            return Exit();
        }, ReportRecipe with { FilterArgs = ["--select", "{filter}"] });
        var filtered = await adapter.TestAsync(filter, default);
        Assert.True(filtered.Passed, filtered.Output);
        var unfiltered = await adapter.TestAsync(null, default);
        Assert.True(unfiltered.Passed, unfiltered.Output);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--help")]
    [InlineData("foo;bar")]
    [InlineData("foo\nbar")]
    public async Task InvalidFilterNeverStartsTheProcess(string filter)
    {
        var result = await Commands(recipe: _recipe with { FilterArgs = ["--select", "{filter}"] }).TestAsync(filter, default);
        Assert.False(result.Passed);
        Assert.Contains("invalid command recipe test filter", result.Output);
    }

    [Fact]
    public async Task JUnit_UsesFreshExternalReportsAndDoesNotFallBackToStdout()
    {
        var reports = new List<string>();
        var adapter = Commands((start, _) =>
        {
            var report = start.ArgumentList[^1];
            Assert.NotEqual("{report}", report);
            Assert.Null(ProjectPaths.TryRelative(_base, report));
            Assert.False(File.Exists(report));
            reports.Add(report);
            if (reports.Count == 1) File.WriteAllText(report, _JUnit);
            return Exit(_Summary);
        }, ReportRecipe);
        var result = await adapter.TestAsync(null, default);
        Assert.True(result.Passed, result.Output);
        Assert.Equal("1 passed, 0 failed, 1 skipped", result.Output);
        Assert.False((await adapter.TestAsync(null, default)).Passed);
        Assert.NotEqual(reports[0], reports[1]);
        Assert.All(reports, report => Assert.False(Directory.Exists(Path.GetDirectoryName(report))));
    }

    [Theory]
    [InlineData(_JUnit, 1)]
    [InlineData("<testsuite tests='1' />", 0)]
    [InlineData("<testsuite><testcase name='one'><skipped/></testcase></testsuite>", 0)]
    [InlineData("<testsuite><testcase name='one'/><testcase name='two'><failure/></testcase></testsuite>", 0)]
    [InlineData("<testsuite><testcase name='one'/><testcase name='two'><error/></testcase></testsuite>", 0)]
    [InlineData("<testsuite tests='2'><testcase name='one'/></testsuite>", 0)]
    [InlineData("<testsuites failures='1'><testsuite><testcase name='one'/></testsuite></testsuites>", 0)]
    [InlineData("<testsuite><testcase name='one' status='notrun'/></testsuite>", 0)]
    [InlineData("<testsuite><testcase name='one'><flakyFailure/></testcase></testsuite>", 0)]
    [InlineData("<testsuite><testcase name='one'/><system-out><failure/></system-out></testsuite>", 0)]
    [InlineData("<testsuite><testcase/></testsuite>", 0)]
    [InlineData("<!DOCTYPE testsuite><testsuite><testcase name='one'/></testsuite>", 0)]
    [InlineData("<testsuite>", 0)]
    public async Task JUnit_RejectsUnprovenSuccess(string xml, int code)
    {
        var result = await Commands((start, _) =>
        {
            File.WriteAllText(start.ArgumentList[^1], xml);
            return Exit(_Summary, code);
        }, ReportRecipe).TestAsync(null, default);
        Assert.False(result.Passed);
    }

    [Fact]
    public async Task JUnit_BoundsReportBeforeReadingXml()
    {
        var result = await Commands((start, _) =>
        {
            using var file = File.Create(start.ArgumentList[^1]);
            file.SetLength((4 << 20) + 1);
            return Exit();
        }, ReportRecipe).TestAsync(null, default);
        Assert.False(result.Passed);
        Assert.Contains("4 MiB", result.Output);
    }

    [SymlinkFact]
    public async Task JUnit_RejectsLinkedEvidenceAndLeavesTargetIntact()
    {
        var prior = Path.Combine(_base, "old.xml");
        File.WriteAllText(prior, _JUnit);
        var result = await Commands((start, _) =>
        {
            File.CreateSymbolicLink(start.ArgumentList[^1], prior);
            return Exit();
        }, ReportRecipe).TestAsync(null, default);
        Assert.False(result.Passed);
        Assert.Equal(_JUnit, File.ReadAllText(prior));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JUnit_RejectsMissingOrReplacedScratchAndSurfacesUnsafeCleanup(bool replace)
    {
        string? scratch = null;
        string? moved = null;
        try
        {
            var result = await Commands((start, _) =>
            {
                var report = start.ArgumentList[^1];
                scratch = Path.GetDirectoryName(report)!;
                moved = scratch + "-moved";
                Directory.Move(scratch, moved);
                if (replace)
                {
                    Directory.CreateDirectory(scratch);
                    File.WriteAllText(report, _JUnit);
                }
                return Exit();
            }, ReportRecipe).TestAsync(null, default);
            Assert.False(result.Passed);
            Assert.True(result.UnsafeOutputs);
            Assert.Contains("scratch cleanup incomplete", result.Output);
            if (replace) Assert.Equal(_JUnit, File.ReadAllText(Path.Combine(scratch!, "junit.xml")));
        }
        finally
        {
            if (Directory.Exists(scratch)) Directory.Delete(scratch!, recursive: true);
            if (Directory.Exists(moved)) Directory.Delete(moved!, recursive: true);
        }
    }

    [Fact]
    public async Task InterruptedProcess_WithUnconfirmedCleanupRetainsScratchAndInvalidatesOutputs()
    {
        string? scratch = null;
        try
        {
            var result = await Commands((start, _) =>
            {
                scratch = start.Environment["TMPDIR"];
                return Exit() with { Canceled = true, CleanupIncomplete = true };
            }).BuildAsync(default);
            Assert.False(result.Passed);
            Assert.True(result.UnsafeOutputs && result.Canceled);
            Assert.True(Directory.Exists(scratch));
        }
        finally
        {
            if (scratch is not null && Directory.Exists(scratch)) Directory.Delete(scratch);
        }
    }
}
