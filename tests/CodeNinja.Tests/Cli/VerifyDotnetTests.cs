using System.Diagnostics;
using CodeNinja.Cli;
using CodeNinja.Config;

namespace CodeNinja.Tests.Cli;

public sealed class VerifyDotnetTests : IDisposable
{
    private const string _Solution = "My Solution.slnx";
    private const string _Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
            <PackageReference Include="xunit" Version="2.9.3" />
            <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
          </ItemGroup>
        </Project>
        """;
    private string Trx => _template.Replace("/work/", System.Security.SecurityElement.Escape(_root) + "/");
    private const string _template = """
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="a" testName="Sample.A" outcome="Passed" />
            <UnitTestResult testId="b" testName="Sample.B" outcome="NotExecuted" />
          </Results>
          <TestDefinitions>
            <UnitTest id="a"><TestMethod className="Sample" name="A" codeBase="/work/bin/Debug/net11.0/Sample.Tests.dll" adapterTypeName="executor://xunit/VsTestRunner3/netcore/" /></UnitTest>
            <UnitTest id="b"><TestMethod className="Sample" name="B" codeBase="/work/bin/Debug/net11.0/Sample.Tests.dll" adapterTypeName="executor://xunit/VsTestRunner3/netcore/" /></UnitTest>
          </TestDefinitions>
          <ResultSummary outcome="Completed"><Counters total="2" executed="1" passed="1" failed="0" aborted="0" notExecuted="0" /></ResultSummary>
        </TestRun>
        """;
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("verify-dotnet-").FullName);
    private readonly ManualTimeProvider _clock = new();
    private readonly List<string> _progress = [];

    public VerifyDotnetTests()
    {
        File.WriteAllText(Path.Combine(_root, _Solution), "<Solution><Project Path=\"Sample.Tests.csproj\" /></Solution>");
        File.WriteAllText(Path.Combine(_root, "Sample.Tests.csproj"), _Project);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private VerifyDotnet Adapter(Func<ProcessStartInfo, ProcessRunOptions, ProcessRunResult> run) => new(_root, _Solution, _progress.Add)
    {
        Dotnet = Path.Combine(_root, "dotnet"),
        Clock = _clock,
        Run = (start, options, _) => Task.FromResult(run(start, options))
    };

    private static ProcessRunResult Exit(int code = 0, string text = "") => new(code, text, "", false, false, false);

    [Fact]
    public async Task IdentityUsesSelectedSdkAndHostBytesWithoutRequiringALockFile()
    {
        var host = Path.Combine(_root, "dotnet");
        File.WriteAllText(host, "host A");
        var sdk = "11.0.101";
        var adapter = Adapter((start, options) =>
        {
            Assert.Equal(_root, start.WorkingDirectory);
            Assert.Equal(host, start.FileName);
            Assert.Equal("--version", Assert.Single(start.ArgumentList));
            Assert.NotNull(options.Timeout);
            return Exit(text: sdk + "\n");
        });

        var first = await adapter.IdentityAsync(default);
        Assert.NotNull(first);
        Assert.Equal(first, await adapter.IdentityAsync(default));
        sdk = "12.0.100-preview.1";
        Assert.NotEqual(first, await adapter.IdentityAsync(default));
        sdk = "11.0.101";
        var modified = File.GetLastWriteTimeUtc(host);
        File.WriteAllText(host, "host B");
        File.SetLastWriteTimeUtc(host, modified);
        Assert.NotEqual(first, await adapter.IdentityAsync(default));
    }

    [Theory]
    [InlineData(1, "11.0.101")]
    [InlineData(0, "")]
    [InlineData(0, "not an SDK version")]
    public async Task UnavailableSdkDisablesReuseButDoesNotPreventAnOrdinaryBuild(int exitCode, string output)
    {
        File.WriteAllText(Path.Combine(_root, "dotnet"), "host");
        var adapter = Adapter((start, _) => start.ArgumentList[0] == "--version" ? Exit(exitCode, output) : Exit());
        Assert.Null(await adapter.IdentityAsync(default));
        Assert.True((await adapter.BuildAsync(default)).Passed);
    }

    [Fact]
    public async Task Build_UsesFixedFlags_ReportsActivityAndSilence_AndKeepsCompilerLocations()
    {
        var adapter = Adapter((start, options) =>
        {
            Assert.Equal(_root, start.WorkingDirectory);
            Assert.Equal(Path.Combine(_root, "dotnet"), start.FileName);
            Assert.Equal(new[] { "build", _Solution, "-c", "Debug", "-nr:false", "-warnaserror", "--no-incremental", "--disable-build-servers" }, start.ArgumentList);
            Assert.Equal(TimeSpan.FromSeconds(600), options.Timeout);
            Assert.True(options.MergeOutput && options.ReportCancellation);
            Assert.Null(options.OnStdoutLine);
            Assert.Null(options.OnStderrLine);
            _clock.Advance(TimeSpan.FromSeconds(15));
            _clock.Advance(TimeSpan.FromSeconds(10));
            options.OnOutputActivity!();
            _clock.Advance(TimeSpan.FromSeconds(5));
            var text = new string('x', options.MaxCapturedChars - 35) + "\n\x1b[31mMy Code.cs(4,5): error CS1030";
            return Exit(1, text) with { StdoutCapped = true };
        });

        var result = await adapter.BuildAsync(default);
        Assert.False(result.Passed);
        Assert.False(result.UnsafeOutputs);
        Assert.DoesNotContain('\x1b', result.Output);
        Assert.Contains("output omitted", result.Output);
        Assert.Contains("My Code.cs(4,5): error CS1030", result.Output);
        Assert.Equal(new[] { "building · 15s elapsed · silent 15s", "building · 30s elapsed · silent 5s" }, _progress);
        Assert.Equal(0, _clock.Waiting);
    }

    [Fact]
    public async Task Test_UsesTheSameSolutionAndFreshDirectories_NoSecondCompile()
    {
        const string filter = "FullyQualifiedName~Sample.A";
        var directories = new List<string>();
        var adapter = Adapter((start, _) =>
        {
            Assert.Equal(_root, start.WorkingDirectory);
            var directory = start.ArgumentList[^1];
            Assert.True(Directory.Exists(directory));
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
            var args = new List<string> { "test", _Solution, "-c", "Debug", "-nr:false", "--no-build", "--no-restore" };
            if (directories.Count == 0) args.AddRange(["--filter", filter]);
            args.AddRange(["--logger", "trx", "--results-directory", directory]);
            Assert.Equal(args, start.ArgumentList);
            directories.Add(directory);
            File.WriteAllText(Path.Combine(directory, "run.trx"), Trx);
            return Exit();
        });

        foreach (var selection in new string?[] { filter, null })
        {
            var result = await adapter.TestAsync(selection, default);
            Assert.True(result.Passed, result.Output);
            Assert.Equal("1 passed, 0 failed, 1 skipped", result.Output);
            Assert.False(Directory.Exists(directories[^1]));
        }
        Assert.NotEqual(directories[0], directories[1]);
    }

    private Task<VerifyExecution> TestWithResultsAsync(string trx, string filter) => Adapter((start, _) =>
    {
        File.WriteAllText(Path.Combine(start.ArgumentList[^1], "run.trx"), trx);
        return Exit();
    }).TestAsync(filter, default);

    [Theory]
    [InlineData("")]
    [InlineData(" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"")]
    public async Task Test_BindsTrxToTheDeclaredDebugAssembly(string xmlns)
    {
        var project = _Project.Replace("<Project Sdk=", $"<Project{xmlns} Sdk=")
            .Replace("</PropertyGroup>", "<AssemblyName>Custom.Tests</AssemblyName></PropertyGroup>");
        File.WriteAllText(Path.Combine(_root, "Sample.Tests.csproj"), project);
        const string filter = "FullyQualifiedName~Sample";

        var matching = await TestWithResultsAsync(Trx.Replace("Sample.Tests.dll", "Custom.Tests.dll"), filter);
        Assert.True(matching.Passed, matching.Output);
        var stale = await TestWithResultsAsync(Trx, filter);
        Assert.False(stale.Passed);
        Assert.Contains("unexpected test assembly", stale.Output);
    }

    [Theory]
    [InlineData("FullyQualifiedName=Sample.NoSuchTest")]
    [InlineData("FullyQualifiedName=Sample.B")] // Only the skipped method matches.
    [InlineData("FullyQualifiedName=Sample")]
    [InlineData("FullyQualifiedName~Other")]
    public async Task Test_RejectsUnrelatedSuccessEvenWhenDisplayNameMatches(string filter)
    {
        var displayName = filter[(filter.IndexOfAny(['=', '~']) + 1)..];
        var trx = Trx.Replace("testName=\"Sample.A\"", $"testName=\"{displayName}\"");
        var result = await TestWithResultsAsync(trx, filter);
        Assert.False(result.Passed);
        Assert.Contains("does not match the requested filter", result.Output);
    }

    [Theory]
    [InlineData("FullyQualifiedName=sample.a", false)]
    [InlineData("FullyQualifiedName~PLE.a", false)]
    [InlineData("FullyQualifiedName~sample", true)]
    public async Task Test_RequiresEveryExecutedMethodToMatch(string filter, bool expected)
    {
        var result = await TestWithResultsAsync(BothPassed, filter);
        Assert.Equal(expected, result.Passed);
    }

    private string BothPassed => Trx.Replace("NotExecuted", "Passed").Replace("executed=\"1\" passed=\"1\"", "executed=\"2\" passed=\"2\"");

    [Theory]
    [InlineData("FullyQualifiedName=sample.a", true)]
    [InlineData("FullyQualifiedName~PLE.a", true)]
    [InlineData("FullyQualifiedName~Other", false)]
    public async Task Test_TheoryRowsMatchMethodNotArguments(string filter, bool expected)
    {
        var trx = BothPassed.Replace("name=\"A\"", "name=\"A(value: Other)\"").Replace("name=\"B\"", "name=\"A(value: 2)\"");
        var result = await TestWithResultsAsync(trx, filter);
        Assert.Equal(expected, result.Passed);
    }

    [Theory]
    [InlineData("className=\"Sample\"", "")]
    [InlineData("name=\"A\"", "")]
    [InlineData("<UnitTest id=\"b\"", "<UnitTest id=\"a\"")]
    public async Task Test_RejectsUnverifiableMethodIdentity(string original, string replacement)
    {
        var result = await TestWithResultsAsync(Trx.Replace(original, replacement), "FullyQualifiedName~Sample");
        Assert.False(result.Passed);
        Assert.Contains("invalid or missing TRX evidence", result.Output);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("multiple")]
    [InlineData("empty")]
    [InlineData("malformed")]
    [InlineData("wrong-assembly")]
    [InlineData("wrong-framework")]
    [InlineData("wrong-runner")]
    [InlineData("zero")]
    [InlineData("only-skipped")]
    [InlineData("failed")]
    [InlineData("mismatched")]
    [InlineData("abort-count")]
    [InlineData("aborted")]
    [InlineData("nonzero-exit")]
    public async Task Test_DoesNotTrustExitCodeOrConsoleSummaryAlone(string kind)
    {
        var adapter = Adapter((start, _) =>
        {
            var folder = start.ArgumentList[^1];
            var trx = kind switch
            {
                "missing" => null,
                "empty" => "",
                "malformed" => "<TestRun>",
                "wrong-assembly" => Trx.Replace("Sample.Tests.dll", "Other.Tests.dll"),
                "wrong-framework" => Trx.Replace("net11.0", "net8.0"),
                "wrong-runner" => Trx.Replace("xunit", "other"),
                "zero" => Trx.Replace("total=\"2\"", "total=\"0\"").Replace("executed=\"1\" passed=\"1\"", "executed=\"0\" passed=\"0\""),
                "only-skipped" => Trx.Replace("Passed", "NotExecuted").Replace("executed=\"1\" passed=\"1\"", "executed=\"0\" passed=\"0\""),
                "failed" => Trx.Replace("outcome=\"Passed\" />", "outcome=\"Failed\"><Output><ErrorInfo><Message>assert failed</Message><StackTrace>Sample.cs:line 42</StackTrace></ErrorInfo></Output></UnitTestResult>")
                    .Replace("passed=\"1\" failed=\"0\"", "passed=\"0\" failed=\"1\""),
                "mismatched" => Trx.Replace("total=\"2\"", "total=\"1\""),
                "abort-count" => Trx.Replace("aborted=\"0\"", "aborted=\"1\""),
                "aborted" => Trx.Replace("Completed", "Aborted"),
                _ => Trx
            };
            if (trx is not null) File.WriteAllText(Path.Combine(folder, "run.trx"), trx);
            if (kind == "multiple") File.WriteAllText(Path.Combine(folder, "second.trx"), Trx);
            return Exit(kind == "nonzero-exit" ? 1 : 0, "10 passed");
        });
        var result = await adapter.TestAsync(null, default);
        Assert.False(result.Passed);
        Assert.Contains("10 passed", result.Output);
        if (kind == "failed")
        {
            Assert.Contains("1 failed", result.Output);
            Assert.Contains("Sample.A: assert failed", result.Output);
            Assert.Contains("Sample.cs:line 42", result.Output);
        }
        if (kind is "only-skipped" or "zero") Assert.Contains("no tests executed", result.Output);
    }

    [Fact]
    public async Task Test_DeclinesMultipleTestProjectsBeforeLaunch()
    {
        File.WriteAllText(Path.Combine(_root, _Solution), "<Solution><Project Path=\"Sample.Tests.csproj\" /><Project Path=\"Other.Tests.csproj\" /></Solution>");
        File.WriteAllText(Path.Combine(_root, "Other.Tests.csproj"), _Project);
        var result = await Adapter((_, _) => throw new Exception("must not launch")).TestAsync(null, default);
        Assert.False(result.Passed);
        Assert.Contains("one single-target xUnit project", result.Output);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Build_PropagatesCleanupUncertaintyOnTimeoutAndCancellation(bool canceled, bool unsafeOutputs)
    {
        var adapter = Adapter((_, _) => Exit() with { ExitCode = null, TimedOut = !canceled, Canceled = canceled, CleanupIncomplete = unsafeOutputs });
        var result = await adapter.BuildAsync(default);
        Assert.False(result.Passed);
        Assert.Equal(unsafeOutputs, result.UnsafeOutputs);
        Assert.Equal(canceled, result.Canceled);
        Assert.Contains(canceled ? "canceled" : "timed out", result.Output);
    }
}
