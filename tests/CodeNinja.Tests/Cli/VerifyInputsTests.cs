using System.Security.Cryptography;
using System.Text;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Search;
using CodeNinja.Tests.Tools;

namespace CodeNinja.Tests.Cli;

public sealed class VerifyInputsTests
{
    [Fact]
    public async Task CaptureUsesWorkingBytesAndIgnoresOutputsStateAndCredentials()
    {
        using var repo = new TestCheckout();
        repo.Put(".gitignore", "/*\n!src/\n");
        repo.Put(".git/index", "not a Git index");
        repo.Put("src/App/Program.cs", "dirty\r\nsource\n");
        repo.Put("src/App/Added.cs", "untracked");
        repo.Put("Directory.Build.props", "<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>");
        repo.Put("global.json", "{\"sdk\":{\"version\":\"11.0.100\"}}");
        repo.Put("NuGet.Config", "<configuration><packageSources><clear /></packageSources></configuration>");
        repo.Put("tests/e2e/fixture/tools/mcp/issues.json", "{}");
        repo.Put("tests/e2e/fixture/tests/Host/Program.cs", "fixture source");
        repo.Put("README.md", "runtime fixture");
        repo.Put("src/App/bin/Debug/net11.0/App.dll", "binary");
        repo.Put("src/App/obj/Generated.cs", "generated");
        repo.Put("tests/TestResults/result.trx", "results");
        repo.Put("e2e-out/tools/codeninja", "installed");
        repo.Put(".codeninja/chats/log.jsonl", "state");
        repo.Put(".env", "password");
        repo.Put("src/App/id_ed25519", "private key");
        repo.Put("src/App/local/private.data", "explicitly sensitive");
        var sensitive = new SensitiveFiles(repo.Root, ["src/App/local/**"]);

        var manifest = await VerifyManifest.CaptureAsync(repo.Root, sensitive, default);
        Assert.Matches("^[0-9a-f]{64}$", manifest.Id);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("dirty\r\nsource\n"))), manifest.Files["src/App/Program.cs"]);
        Assert.All(new[] { "src/App/Added.cs", "Directory.Build.props", "global.json", "NuGet.Config", "tests/e2e/fixture/tools/mcp/issues.json", "tests/e2e/fixture/tests/Host/Program.cs", "README.md" }, path =>
            Assert.Contains(path, manifest.Files.Keys));
        Assert.All(new[] { ".git/index", "src/App/bin/Debug/net11.0/App.dll", "src/App/obj/Generated.cs", "tests/TestResults/result.trx", "e2e-out/tools/codeninja", ".codeninja/chats/log.jsonl", ".env", "src/App/id_ed25519", "src/App/local/private.data" }, path =>
            Assert.DoesNotContain(path, manifest.Files.Keys));

        repo.Put("src/App/bin/Debug/net11.0/App.dll", "unrelated output change");
        repo.Put("src/App/local/private.data", "unrelated denied bytes");
        Assert.Equal(manifest.Id, (await VerifyManifest.CaptureAsync(repo.Root, sensitive, default)).Id);
        Assert.Equal("not a Git index", File.ReadAllText(repo.Full(".git/index")));
    }

    [Fact]
    public async Task CaptureExcludesOnlyTheRootAgentInstructionFiles()
    {
        using var repo = new TestCheckout();
        repo.Put("AGENTS.md", "instructions");
        File.CreateHardLink(repo.Full("CLAUDE.md"), repo.Full("AGENTS.md"));
        repo.Put("src/App/AGENTS.md", "fixture");
        repo.Put("src/App/CLAUDE.md", "fixture");

        var manifest = await repo.CaptureAsync();
        Assert.DoesNotContain("AGENTS.md", manifest.Files.Keys);
        Assert.DoesNotContain("CLAUDE.md", manifest.Files.Keys);
        Assert.Contains("src/App/AGENTS.md", manifest.Files.Keys);
        Assert.Contains("src/App/CLAUDE.md", manifest.Files.Keys);
        repo.Put("CLAUDE.md", "new instructions");
        Assert.Equal(manifest.Id, (await repo.CaptureAsync()).Id);
    }

    [Theory]
    [InlineData("src/App/Program.cs")]
    [InlineData("src/App/AGENTS.md")]
    [InlineData("src/App/CLAUDE.md")]
    [InlineData("README.md")]
    public async Task CaptureStillRejectsHardLinkedInputs(string linkedPath)
    {
        using var repo = new TestCheckout();
        repo.Put("AGENTS.md", "instructions");
        File.CreateHardLink(repo.Full(linkedPath), repo.Full("AGENTS.md"));
        var failure = await Assert.ThrowsAsync<IOException>(() => repo.CaptureAsync());
        Assert.Contains(linkedPath, failure.Message);
    }

    [Fact]
    public async Task CaptureStillRejectsHardLinksBetweenOrdinaryFiles()
    {
        using var repo = new TestCheckout();
        repo.Put("src/App/Program.cs", "source");
        File.CreateHardLink(repo.Full("src/App/Other.cs"), repo.Full("src/App/Program.cs"));
        await Assert.ThrowsAsync<IOException>(() => repo.CaptureAsync());
    }

    [Fact]
    public async Task CaptureDetectsContentDespiteMatchingSizeAndTimestampAndDetectsDeletion()
    {
        using var repo = new TestCheckout();
        const string path = "src/App/Program.cs";
        repo.Put(path, "before");
        var stamp = File.GetLastWriteTimeUtc(repo.Full(path));
        var original = await repo.CaptureAsync();
        repo.Put(path, "change");
        File.SetLastWriteTimeUtc(repo.Full(path), stamp);
        var changed = await repo.CaptureAsync();
        Assert.NotEqual(original.Id, changed.Id);
        Assert.NotEqual(original.Files[path], changed.Files[path]);
        File.Delete(repo.Full(path));
        var deleted = await repo.CaptureAsync();
        Assert.NotEqual(changed.Id, deleted.Id);
        Assert.DoesNotContain(path, deleted.Files.Keys);
    }

    [Fact]
    public async Task CaptureIncludesModesWithoutChangingContentDigest()
    {
        if (OperatingSystem.IsWindows()) return;
        using var repo = new TestCheckout();
        repo.Put("fixture.sh", "#!/bin/sh\n");
        var original = await repo.CaptureAsync();
        var script = repo.Full("fixture.sh");
        File.SetUnixFileMode(script, File.GetUnixFileMode(script) ^ UnixFileMode.UserExecute);
        var changed = await repo.CaptureAsync();
        Assert.NotEqual(original.Id, changed.Id);
        Assert.Equal(original.Files["fixture.sh"], changed.Files["fixture.sh"]);
    }

    [Fact]
    public async Task ArtifactFingerprintIsIndependentAndLimitedToConfiguredDebugProjects()
    {
        using var repo = new TestCheckout();
        const string support = "src/Support/Support.csproj", appDll = "src/App/bin/Debug/net11.0/App.dll", supportDll = "src/Support/bin/Debug/net11.0/Support.dll";
        repo.Put("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="..\Support\Support.csproj" /></ItemGroup>
            </Project>
            """);
        repo.Put(support, TestCheckout.OrdinaryProject);
        repo.Put(appDll, "app binary");
        repo.Put(supportDll, "support binary");
        repo.Put("src/App/bin/Debug/net11.0/fixtures/runtime.json", "copied fixture");
        var original = await VerifyManifest.ArtifactsAsync(repo.Root, default);
        Assert.Matches("^[0-9a-f]{64}$", original);
        var projects = await VerifyManifest.ProjectsAsync(repo.Root, "Main.slnx", default);
        Assert.Equal(new[] { repo.Full("src/App/App.csproj"), repo.Full(support) }, projects);

        repo.Put("e2e-out/tools/.store/installed.dll", "unrelated tool");
        repo.Put("src/App/bin/Release/net11.0/App.dll", "unrelated configuration");
        repo.Put("src/App/bin/Debug/net11.0/publish/App.dll", "unrelated publish");
        repo.Put("tests/e2e/fixture/src/App/bin/Debug/net11.0/App.dll", "unrelated fixture binary");
        repo.Put("src/App/Program.cs", "edited source, same output");
        Assert.Equal(original, await VerifyManifest.ArtifactsAsync(repo.Root, "Main.slnx", default));

        var source = await repo.CaptureAsync();
        repo.Put("src/App/bin/Debug/net11.0/fixtures/runtime.json", "tampered fixture");
        Assert.NotEqual(original, await VerifyManifest.ArtifactsAsync(repo.Root, default));
        Assert.Equal(source.Id, (await repo.CaptureAsync()).Id);
        File.Delete(repo.Full(supportDll));
        await Assert.ThrowsAsync<IOException>(() => VerifyManifest.ArtifactsAsync(repo.Root, default));
    }

    [Fact]
    public async Task ConfiguredNestedSolutionDisambiguatesRoots()
    {
        using var repo = new TestCheckout();
        repo.Put("Other.slnx", "<Solution />");
        repo.Put("nested/Configured.slnx", "<Solution><Project Path=\"../src/App/App.csproj\" /></Solution>");
        await Assert.ThrowsAsync<IOException>(() => VerifyManifest.CaptureAsync(repo.Root, new SensitiveFiles(repo.Root), default));
        var capture = await VerifyManifest.CaptureAsync(repo.Root, "nested/Configured.slnx", new SensitiveFiles(repo.Root), default);
        Assert.Contains("nested/Configured.slnx", capture.Files.Keys);
    }

    [Fact]
    public async Task SolutionFoldersLocalTargetsAndWindowsProjectReferencesAreSupported()
    {
        using var repo = new TestCheckout();
        repo.Put("Main.slnx", """
            <Solution>
              <Folder Name="/src/"><Project Path="src/App/App.csproj" /></Folder>
              <Folder Name="/tests/"><Project Path="tests/App.Tests/App.Tests.csproj" /></Folder>
            </Solution>
            """);
        repo.Put("src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <Import Project="Generate.targets" />
            </Project>
            """);
        repo.Put("src/App/Generate.targets", "<Project><Target Name='Generate' BeforeTargets='CoreCompile' /></Project>");
        repo.Put("tests/App.Tests/App.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\..\src\App\App.csproj" />
                <ProjectReference Include="..\WindowsHost\WindowsHost.csproj" Condition="$([MSBuild]::IsOSPlatform('Windows'))" />
              </ItemGroup>
            </Project>
            """);
        repo.Put("tests/WindowsHost/WindowsHost.csproj", TestCheckout.OrdinaryProject);
        repo.Put("global.json", """{"test":{"runner":"VSTest"}}""");

        var manifest = await repo.CaptureAsync();
        Assert.Contains("src/App/Generate.targets", manifest.Files.Keys);
        var projects = await VerifyManifest.ProjectsAsync(repo.Root, "Main.slnx", default);
        Assert.Equal(OperatingSystem.IsWindows(), projects.Contains(repo.Full("tests/WindowsHost/WindowsHost.csproj")));
    }

    [Fact]
    public async Task LegacySolutionWithStandardDebugMappingIsSupported()
    {
        using var repo = new TestCheckout();
        File.Delete(repo.Full("Main.slnx"));
        repo.Put("Main.sln", """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "App", "src\App\App.csproj", "{3E890024-7DCD-4E9D-9E9B-93DBCE916ABA}"
            EndProject
            Global
                GlobalSection(SolutionConfigurationPlatforms) = preSolution
                    Debug|Any CPU = Debug|Any CPU
                EndGlobalSection
                GlobalSection(ProjectConfigurationPlatforms) = postSolution
                    {3E890024-7DCD-4E9D-9E9B-93DBCE916ABA}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                    {3E890024-7DCD-4E9D-9E9B-93DBCE916ABA}.Debug|Any CPU.Build.0 = Debug|Any CPU
                EndGlobalSection
            EndGlobal
            """);
        var capture = await VerifyManifest.CaptureAsync(repo.Root, "Main.sln", new SensitiveFiles(repo.Root), default);
        Assert.Contains("Main.sln", capture.Files.Keys);
    }

    [Fact]
    public async Task LegacySolutionRejectsProjectEnabledOnlyForAnotherDebugPlatform()
    {
        using var repo = new TestCheckout();
        repo.Put("Main.sln", """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "App", "src\App\App.csproj", "{3E890024-7DCD-4E9D-9E9B-93DBCE916ABA}"
            EndProject
            Global
                GlobalSection(SolutionConfigurationPlatforms) = preSolution
                    Debug|Any CPU = Debug|Any CPU
                    Debug|x64 = Debug|x64
                EndGlobalSection
                GlobalSection(ProjectConfigurationPlatforms) = postSolution
                    {3E890024-7DCD-4E9D-9E9B-93DBCE916ABA}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                    {3E890024-7DCD-4E9D-9E9B-93DBCE916ABA}.Debug|x64.ActiveCfg = Debug|Any CPU
                    {3E890024-7DCD-4E9D-9E9B-93DBCE916ABA}.Debug|x64.Build.0 = Debug|Any CPU
                EndGlobalSection
            EndGlobal
            """);
        var failure = await Assert.ThrowsAsync<IOException>(() => VerifyManifest.CaptureAsync(repo.Root, "Main.sln", new SensitiveFiles(repo.Root), default));
        Assert.Contains("Debug must build every solution project", failure.Message);
    }

    [Theory]
    [InlineData("<Project><PropertyGroup><BaseOutputPath>elsewhere</BaseOutputPath></PropertyGroup></Project>")]
    [InlineData("<Project><Import Project=\"../outside.props\" /></Project>")]
    [InlineData("<Project><PropertyGroup><TargetFrameworks>net10.0;net11.0</TargetFrameworks></PropertyGroup></Project>")]
    [InlineData("<!DOCTYPE Project [<!ENTITY x SYSTEM 'file:///etc/passwd'>]><Project>&x;</Project>")]
    public async Task CaptureRejectsUnsupportedImplicitBuildConfig(string xml)
    {
        using var repo = new TestCheckout();
        repo.Put("Directory.Build.props", xml);
        await Assert.ThrowsAsync<IOException>(() => repo.CaptureAsync());
    }

    [Theory]
    [InlineData("<PropertyGroup><VSTestTestCaseFilter>FullyQualifiedName~SomeOtherTest</VSTestTestCaseFilter></PropertyGroup>")]
    [InlineData("<PropertyGroup><RunSettingsFilePath>custom.runsettings</RunSettingsFilePath></PropertyGroup>")]
    [InlineData("<PropertyGroup><vsTestConsolePath>custom.dll</vsTestConsolePath></PropertyGroup>")]
    [InlineData("<PropertyGroup><TestingPlatformDotnetTestSupport>true</TestingPlatformDotnetTestSupport></PropertyGroup>")]
    [InlineData("<Target Name='VSTest' />")]
    [InlineData("<UsingTask TaskName='Microsoft.TestPlatform.Build.Tasks.VSTestTask' AssemblyFile='custom.dll' />")]
    public async Task CaptureRejectsTestOverridesInProjectsAndImports(string elements)
    {
        using var repo = new TestCheckout();
        repo.Put("src/App/App.csproj", TestCheckout.OrdinaryProject.Replace("</Project>", elements + "</Project>", StringComparison.Ordinal));
        var failure = await Assert.ThrowsAsync<IOException>(() => repo.CaptureAsync());
        Assert.Contains("unsupported test runner", failure.Message);

        repo.Put("src/App/App.csproj", TestCheckout.OrdinaryProject.Replace("</Project>", "<Import Project='Other.targets' /></Project>", StringComparison.Ordinal));
        repo.Put("src/App/Other.targets", "<Project>" + elements + "</Project>");
        failure = await Assert.ThrowsAsync<IOException>(() => repo.CaptureAsync());
        Assert.Contains("unsupported test runner", failure.Message);
    }

    [Fact]
    public async Task CaptureRejectsNonVSTestRunnerInGlobalJson()
    {
        using var repo = new TestCheckout();
        repo.Put("global.json", """{"test":{"runner":"Microsoft.Testing.Platform"}}""");
        var failure = await Assert.ThrowsAsync<IOException>(() => repo.CaptureAsync());
        Assert.Contains("the test runner must be VSTest", failure.Message);
    }

    [Fact]
    public async Task CaptureRefusesInlineNuGetCredentials()
    {
        using var repo = new TestCheckout();
        repo.Put("nuget.config", "<configuration><packageSourceCredentials><fake><add key='Password' value='fake-password'/></fake></packageSourceCredentials></configuration>");
        var failure = await Assert.ThrowsAsync<IOException>(() => repo.CaptureAsync());
        Assert.DoesNotContain("fake-password", failure.Message);
    }

    [Fact]
    public async Task CaptureRefusesOversizedFilesAndHonorsCancellation()
    {
        using var repo = new TestCheckout();
        using (var stream = File.Create(repo.Full("large.data"))) stream.SetLength(17L * 1024 * 1024);
        await Assert.ThrowsAsync<IOException>(() => repo.CaptureAsync());
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VerifyManifest.CaptureAsync(repo.Root, new SensitiveFiles(repo.Root), canceled.Token));
    }

    [SymlinkFact]
    public async Task CaptureAndArtifactsRefuseLinks()
    {
        using var repo = new TestCheckout();
        repo.Put("readme.txt", "not a binary");
        var link = repo.Full("src/App/linked.cs");
        File.CreateSymbolicLink(link, repo.Full("readme.txt"));
        await Assert.ThrowsAsync<IOException>(() => repo.CaptureAsync());
        File.Delete(link);
        repo.Put("outside/Debug/net11.0/App.dll", "not the configured output");
        Directory.CreateSymbolicLink(repo.Full("src/App/bin"), repo.Full("outside"));
        await Assert.ThrowsAsync<IOException>(() => VerifyManifest.ArtifactsAsync(repo.Root, default));
    }

    [SymlinkTheory]
    [InlineData("src/App/bin")]
    [InlineData("src/App/bin/Debug")]
    [InlineData("src/App/bin/Debug/net11.0")]
    [InlineData("src/App/obj")]
    [InlineData("src/App/obj/Debug")]
    [InlineData("src/App/obj/Debug/net11.0/ref")]
    public async Task PreflightRejectsLinkedOutputDirectories(string linkedPath)
    {
        using var repo = new TestCheckout();
        var target = Directory.CreateDirectory(repo.Full("other")).FullName;
        Directory.CreateDirectory(Path.GetDirectoryName(repo.Full(linkedPath))!);
        Directory.CreateSymbolicLink(repo.Full(linkedPath), target);
        var failure = await Assert.ThrowsAsync<IOException>(() => repo.CaptureAsync());
        Assert.Contains(linkedPath, failure.Message);
        await Assert.ThrowsAsync<IOException>(() => VerifyManifest.ProjectsAsync(repo.Root, "Main.slnx", default));
    }

    [SymlinkFact]
    public async Task PreflightDoesNotInspectUnselectedProjectOutputDirectories()
    {
        using var repo = new TestCheckout();
        repo.Put("fixture/Fixture.csproj", TestCheckout.OrdinaryProject);
        Directory.CreateSymbolicLink(repo.Full("fixture/obj"), repo.Full("src/App"));
        Assert.Contains("fixture/Fixture.csproj", (await repo.CaptureAsync()).Files.Keys);
    }

    [Fact]
    public async Task CaptureRefusesSpecialFilesWithoutOpeningThem()
    {
        if (OperatingSystem.IsWindows()) return;
        using var repo = new TestCheckout();
        await TestFifo.CreateAsync(repo.Full("src/App/fifo"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<IOException>(() => VerifyManifest.CaptureAsync(repo.Root, new SensitiveFiles(repo.Root), timeout.Token).WaitAsync(timeout.Token));
    }

    private sealed class TestCheckout : IDisposable
    {
        internal const string OrdinaryProject = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>";
        internal string Root { get; } = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("verify-inputs-").FullName);

        internal TestCheckout()
        {
            Put("Main.slnx", "<Solution><Project Path=\"src/App/App.csproj\" /></Solution>");
            Put("src/App/App.csproj", OrdinaryProject);
        }

        internal string Full(string path) => Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));
        internal void Put(string path, string value)
        {
            var full = Full(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, value);
        }

        internal Task<VerifyManifest> CaptureAsync() => VerifyManifest.CaptureAsync(Root, "Main.slnx", new SensitiveFiles(Root), default);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
