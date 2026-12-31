using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

public sealed class VerifySnapshotFilesTests
{
    [Fact]
    public async Task PortableCopyUsesDeclaredRawBytesAndModesIncludingIgnoredContentAndEmptyDirectories()
    {
        using var sandbox = new Sandbox();
        var files = sandbox.Portable(["shared/input"], ["shared/output"]);
        sandbox.Put(".gitignore", "*\n");
        sandbox.Put("Unrelated.slnx", "not an MSBuild descriptor");
        sandbox.Put("shared/output/stale.bin", "not a source input");
        sandbox.Put("shared/input/.DS_Store", "finder metadata");
        sandbox.Put("shared/input/__pycache__/stale.pyc", "do not import stale code");
        sandbox.Put("shared/undeclared.txt", "outside the selected input root");
        const string input = "shared/input/bin/obj/raw.log";
        byte[] bytes = [0xff, 0x00, 13, 10, 0xfe, 0x00, 0x77];
        var source = sandbox.Put(input, "");
        File.WriteAllBytes(source, bytes);
        Directory.CreateDirectory(sandbox.Live("shared/input/empty"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(source, File.GetUnixFileMode(source) | UnixFileMode.UserExecute);

        var capture = await files.CaptureAsync(sandbox.Mirror, default);
        Assert.Single(capture.Files);
        Assert.Contains(input, capture.Files.Keys);
        Assert.Equal(bytes, File.ReadAllBytes(sandbox.Private(input)));
        Assert.True(Directory.Exists(sandbox.Private("shared/input/empty")));
        Assert.False(Directory.Exists(sandbox.Private("shared/output")));
        Assert.False(File.Exists(sandbox.Private("shared/undeclared.txt")));
        if (!OperatingSystem.IsWindows()) Assert.Equal(File.GetUnixFileMode(source), File.GetUnixFileMode(sandbox.Private(input)));
        sandbox.Put("shared/output/artifact.bin", "different live output");
        Assert.Equal(capture.Id, (await files.CaptureAsync(destination: null, default)).Id);
        sandbox.Put("shared/output/artifact.bin", "private output", mirror: true);
        Assert.Equal(capture.Id, (await files.InspectAsync(sandbox.Mirror, default)).Id);

        Directory.Delete(sandbox.Live("shared/input/empty"));
        Assert.NotEqual(capture.Id, (await files.CaptureAsync(destination: null, default)).Id);
        Assert.Equal(capture.Id, (await files.InspectAsync(sandbox.Mirror, default)).Id);
        File.Delete(sandbox.Private(input));
        Assert.NotEqual(capture.Id, (await files.InspectAsync(sandbox.Mirror, default)).Id);
    }

    [Fact]
    public async Task AutomaticDiscoveryKeepsUntrackedSourcesAndSkipsGeneratedAndSensitivePaths()
    {
        using var sandbox = new Sandbox();
        var files = sandbox.Portable([], ["generated/payload"], extraSensitive: ["src/private.txt"], exclude: ["notes/**/*.txt", "ignored"]);
        foreach (var name in new[] { "node_modules", ".venv", "venv", "target", "dist", "build", "out", "coverage", "__pycache__", ".pytest_cache", ".git", ".codeninja", "secrets" })
            sandbox.Put($"src/{name}/stale", "omit");
        foreach (var path in new[] { "src/private.txt", ".env.local", "src/data.pem", "trace.log", "notes/temp.txt", "notes/a/b/temp.txt", "ignored/file", "generated/payload/old" })
            sandbox.Put(path, "omit");
        sandbox.Put(".gitignore", "*\n");
        sandbox.Put("bin/obj/source.py", "untracked");
        sandbox.Put("tools/build", "executable, not a directory");

        var inputs = await files.CaptureAsync(sandbox.Mirror, default);
        Assert.Equal([".gitignore", "bin/obj/source.py", "tools/build"], inputs.Files.Keys.Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(sandbox.Private("src/node_modules")));
        Assert.False(Directory.Exists(sandbox.Private("generated/payload")));
        sandbox.Put("src/build/stale", "irrelevant edit");
        sandbox.Put("notes/temp.txt", "excluded edit");
        Assert.Equal(inputs.Id, (await files.CaptureAsync(null, default)).Id);
        sandbox.Put("bin/obj/source.py", "dirty");
        Assert.NotEqual(inputs.Id, (await files.CaptureAsync(null, default)).Id);
    }

    [Fact]
    public async Task GlobsAreRootRelativeRecursiveAndCaseSensitiveWithExplicitOverrides()
    {
        using var sandbox = new Sandbox();
        var files = sandbox.Portable(["src/**/a?.py", "build/*.cs", "data-*"], ["src/**/*.gen.py", "dist/**/app?.dll"], exclude: ["**/omit", "**/a9.py"]);
        foreach (var path in new[] { "src/a1.py", "src/sub/deep/a2.py", "build/input.cs", "data-a/nested/raw" }) sandbox.Put(path, "keep");
        foreach (var path in new[] { "src/a9.py", "src/aXX.py", "src/a3.PY", "src/omit/a4.py", "src/dist/a5.py", "src/unused/other", "other/src/a1.py", "build/sub/no.cs", "src/stale.gen.py", "dist/app1.dll" })
            sandbox.Put(path, "omit");
        var inputs = await files.CaptureAsync(sandbox.Mirror, default);
        Assert.Equal(["build/input.cs", "data-a/nested/raw", "src/a1.py", "src/sub/deep/a2.py"], inputs.Files.Keys.Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(sandbox.Private("src/unused")));
        sandbox.Put("src/new.gen.py", "generated", mirror: true);
        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(sandbox.Mirror, default));
        sandbox.Put("dist/pkg/app1.dll", "binary", mirror: true);
        Assert.NotEmpty(await files.ArtifactsAsync(sandbox.Mirror, default));
        Assert.Equal(inputs.Id, (await files.InspectAsync(sandbox.Mirror, default)).Id);
        sandbox.Put("src/a3.py", "not an output", mirror: true);
        await Assert.ThrowsAsync<IOException>(() => files.InspectAsync(sandbox.Mirror, default));
    }

    [Fact]
    public async Task MissingExcludedOrEmptyInputSelectionsCannotStartABuild()
    {
        using var sandbox = new Sandbox();
        Directory.CreateDirectory(sandbox.Live("empty"));
        sandbox.Put(".env", "not an input");
        await Assert.ThrowsAsync<IOException>(() => sandbox.Portable([], []).CaptureAsync(null, default));
        sandbox.Put("src/run.py", "code");
        await Assert.ThrowsAsync<IOException>(() => sandbox.Portable(["empty"], []).CaptureAsync(null, default));
        await Assert.ThrowsAsync<IOException>(() => sandbox.Portable(["src/*.py", "missing"], []).CaptureAsync(null, default));
        await Assert.ThrowsAsync<IOException>(() => sandbox.Portable(["src/*.py", "tests/**/*.py"], []).CaptureAsync(null, default));
        await Assert.ThrowsAsync<IOException>(() => sandbox.Portable(["src/*.py"], [], exclude: ["src/run.py"]).CaptureAsync(null, default));
    }

    [Fact]
    public async Task InferenceUsesFrozenNamesIncludingAncestorsAndEmptyDirectoriesDespiteLaterLiveScans()
    {
        using var sandbox = new Sandbox();
        var files = sandbox.Portable(["pkg/**/*.py", "pkg/empty"], []);
        sandbox.Put("pkg/src/main.py", "before");
        Directory.CreateDirectory(sandbox.Live("pkg/empty"));
        var inputs = await files.CaptureAsync(sandbox.Mirror, default);
        sandbox.Put("pkg/src/helper.py", "generated", mirror: true);
        sandbox.Put("pkg/empty/new.bin", "new", mirror: true);
        var artifacts = await files.ArtifactsAsync(sandbox.Mirror, default);
        Assert.NotEmpty(artifacts);
        sandbox.Put("pkg/src/helper.py", "new live input");
        File.Delete(sandbox.Live("pkg/src/main.py"));
        var observations = await Task.WhenAll(files.CaptureAsync(null, default), files.InspectAsync(sandbox.Mirror, default));
        Assert.NotEqual(inputs.Id, observations[0].Id);
        Assert.Equal(inputs.Id, observations[1].Id);
        Assert.Equal(artifacts, await files.ArtifactsAsync(sandbox.Mirror, default));
        sandbox.Put("pkg/src/helper.py", "tampering", mirror: true);
        Assert.NotEqual(artifacts, await files.ArtifactsAsync(sandbox.Mirror, default));
        sandbox.Put("pkg/src/main.py", "edited", mirror: true);
        Assert.NotEqual(inputs.Id, (await files.InspectAsync(sandbox.Mirror, default)).Id);
        File.Delete(sandbox.Private("pkg/src/main.py"));
        Assert.NotEqual(inputs.Id, (await files.InspectAsync(sandbox.Mirror, default)).Id);
        sandbox.Put("pkg/src/main.py", "before", mirror: true);
        Directory.Delete(sandbox.Private("pkg/empty"), recursive: true);
        Assert.NotEqual(inputs.Id, (await files.InspectAsync(sandbox.Mirror, default)).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyInferredArtifactsAreCheckedButNotEligibleForReuse(bool emptyFile)
    {
        using var sandbox = new Sandbox();
        var files = sandbox.Portable([], []);
        sandbox.Put("run.py", "code");
        await files.CaptureAsync(sandbox.Mirror, default);
        if (emptyFile) sandbox.Put("out/empty", "", mirror: true);
        Assert.Empty(await files.ArtifactsAsync(sandbox.Mirror, default));
        Assert.Empty(await files.ArtifactsAsync(sandbox.Mirror, default));
        Directory.CreateDirectory(sandbox.Private("new-empty-dir"));
        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(sandbox.Mirror, default));
    }

    [SymlinkFact]
    public async Task DiscoveryPrunesGeneratedLinksWithoutSkippingRegularBuildScripts()
    {
        using var sandbox = new Sandbox();
        sandbox.Put("tools/build", "executable");
        Directory.CreateSymbolicLink(sandbox.Live("node_modules"), sandbox.Live("tools"));
        Directory.CreateSymbolicLink(sandbox.Live("dist"), sandbox.Live("missing"));
        var capture = await sandbox.Portable([], []).CaptureAsync(sandbox.Mirror, default);
        Assert.Equal("tools/build", Assert.Single(capture.Files.Keys));
        Assert.Null(TurnNode.Inspect(sandbox.Private("node_modules")));
        Assert.Null(TurnNode.Inspect(sandbox.Private("dist")));
        await Assert.ThrowsAsync<IOException>(() => sandbox.Portable(["node_modules"], []).CaptureAsync(null, default));
    }

    [Fact]
    public async Task ExclusionWinsBeforeLiteralAliasValidation()
    {
        using var sandbox = new Sandbox();
        sandbox.Put("src/README.md", "selected");
        if (!File.Exists(sandbox.Live("src/readme.md"))) sandbox.Put("src/readme.md", "not selected");
        // Unlike the two README spellings, an excluded alias of an output can be created on any volume.
        sandbox.Put("logs/REPORT.txt", "not selected");
        var files = sandbox.Portable(["src/README.md"], ["logs/report.txt"], exclude: ["src/readme.md", "logs/REPORT.txt"]);
        var capture = await files.CaptureAsync(sandbox.Mirror, default);
        Assert.Equal("src/README.md", Assert.Single(capture.Files.Keys));
        Assert.Equal(capture.Id, (await files.InspectAsync(sandbox.Mirror, default)).Id);
    }

    [SymlinkFact]
    public async Task AutomaticDiscoveryDoesNotFollowLinksOrPromoteUnsafeWrites()
    {
        using var sandbox = new Sandbox();
        var files = sandbox.Portable([], [], exclude: ["ignored"]);
        var source = sandbox.Put("src/run.py", "code");
        Directory.CreateSymbolicLink(sandbox.Live("ignored"), sandbox.Live("src"));
        await files.CaptureAsync(sandbox.Mirror, default);
        File.CreateSymbolicLink(sandbox.Live("link"), source);
        await Assert.ThrowsAsync<IOException>(() => files.CaptureAsync(null, default));
        File.CreateSymbolicLink(sandbox.Private("link"), source);
        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(sandbox.Mirror, default));
        File.Delete(sandbox.Private("link"));
        sandbox.Put("out/.env", "restricted", mirror: true);
        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(sandbox.Mirror, default));
    }

    [Fact]
    public async Task TestOnlyDoesNotInferWritesAsOutputs()
    {
        using var sandbox = new Sandbox();
        var files = new VerifySnapshotFiles(sandbox.Root, new(VerifyToolSettings.Snapshot, Recipe: new() { Test = ["python3", "check.py"] }), new(sandbox.Root));
        sandbox.Put("check.py", "code");
        await files.CaptureAsync(sandbox.Mirror, default);
        sandbox.Put("out/new", "not allowed", mirror: true);
        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(sandbox.Mirror, default));
        await Assert.ThrowsAsync<IOException>(() => files.InspectAsync(sandbox.Mirror, default));
    }

    [Fact]
    public async Task ArtifactsRequireEveryDeclaredRootAndRejectUnknownMirrorPaths()
    {
        using var sandbox = new Sandbox();
        var files = sandbox.Portable(["src.py"], ["build/payload", "summary.txt"]);
        sandbox.Put("src.py", "source");
        var inputs = await files.CaptureAsync(sandbox.Mirror, default);
        sandbox.Put("build/payload/only.txt", "", mirror: true);
        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(sandbox.Mirror, default));
        var output = sandbox.Put("build/payload/only.txt", "same size", mirror: true);
        sandbox.Put("summary.txt", "", mirror: true);
        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(sandbox.Mirror, default));
        sandbox.Put("summary.txt", "summary", mirror: true);
        var artifacts = await files.ArtifactsAsync(sandbox.Mirror, default);
        var time = File.GetLastWriteTimeUtc(output);
        sandbox.Put("build/payload/only.txt", "diff size", mirror: true);
        File.SetLastWriteTimeUtc(output, time);
        var changed = await files.ArtifactsAsync(sandbox.Mirror, default);
        Assert.NotEqual(artifacts, changed);
        Directory.CreateDirectory(sandbox.Private("build/payload/empty"));
        Assert.NotEqual(changed, await files.ArtifactsAsync(sandbox.Mirror, default));
        Assert.Equal(inputs.Id, (await files.InspectAsync(sandbox.Mirror, default)).Id);

        sandbox.Put("build/undeclared.bin", "not a declared output", mirror: true);
        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(sandbox.Mirror, default));
        await Assert.ThrowsAsync<IOException>(() => files.InspectAsync(sandbox.Mirror, default));
    }

    [Theory]
    [InlineData("src/.env.development")]
    [InlineData("src/.agents/plans/a.md")]
    [InlineData("src/.git/config")]
    [InlineData("src/private.txt")]
    [InlineData("src/credentials/data")]
    public async Task PortableRejectsRestrictedContentWithinRequiredDirectory(string path)
    {
        using var sandbox = new Sandbox();
        var files = sandbox.Portable(["src"], ["out"], extraSensitive: ["src/private.txt"]);
        sandbox.Put(path, "withhold");
        await Assert.ThrowsAsync<IOException>(() => files.CaptureAsync(sandbox.Mirror, default));
        Assert.False(File.Exists(sandbox.Private(path)));
    }

    [Theory]
    [InlineData("<configuration><packageSourceCredentials><feed><add key='Password' value='fake-secret' /></feed></packageSourceCredentials></configuration>")]
    [InlineData("<configuration><packageSources><add key='feed' value='https://name:fake-secret@example.org/' /></packageSources></configuration>")]
    public async Task PortableRejectsInlineNugetCredentialsBeforeCopying(string xml)
    {
        using var sandbox = new Sandbox();
        var files = sandbox.Portable(["src/bin"], ["out"]);
        sandbox.Put("src/bin/NuGet.Config", xml);
        var error = await Assert.ThrowsAsync<IOException>(() => files.CaptureAsync(sandbox.Mirror, default));
        Assert.DoesNotContain("fake-secret", error.Message);
        Assert.False(File.Exists(sandbox.Private("src/bin/NuGet.Config")));
    }

    [SymlinkFact]
    public async Task PortableRejectsSelectedLinksButDoesNotFollowLiveOutputs()
    {
        using var sandbox = new Sandbox();
        var files = sandbox.Portable(["src"], ["out"]);
        sandbox.Put("src/input", "working input");
        Directory.CreateSymbolicLink(sandbox.Live("out"), sandbox.Live("src"));
        await files.CaptureAsync(sandbox.Mirror, default);
        Assert.Null(new DirectoryInfo(sandbox.Private("out")).LinkTarget);
        Directory.CreateSymbolicLink(sandbox.Private("out"), sandbox.Live("src"));
        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(sandbox.Mirror, default));

        File.CreateSymbolicLink(sandbox.Live("src/link"), sandbox.Live("src/input"));
        await Assert.ThrowsAsync<IOException>(() => files.CaptureAsync(destination: null, default));
        File.Delete(sandbox.Live("src/link"));
        File.CreateHardLink(sandbox.Live("src/link"), sandbox.Live("src/input"));
        await Assert.ThrowsAsync<IOException>(() => files.CaptureAsync(destination: null, default));
    }

    [Fact]
    public async Task PortableRejectsAliasOfDeclaredRootAndBoundsSourcesAndOutputs()
    {
        using var sandbox = new Sandbox();
        var files = sandbox.Portable(["src"], ["out"]);
        sandbox.Put("SRC/input", "incorrect case");
        await Assert.ThrowsAsync<IOException>(() => files.CaptureAsync(destination: null, default));
        Directory.Delete(sandbox.Live("SRC"), recursive: true);
        var source = sandbox.Put("src/input", "");
        using (var stream = File.OpenWrite(source)) stream.SetLength((16L << 20) + 1);
        await Assert.ThrowsAsync<IOException>(() => files.CaptureAsync(destination: null, default));
        sandbox.Put("src/input", "small");
        await files.CaptureAsync(sandbox.Mirror, default);
        sandbox.Put("out", "");
        Assert.False(File.Exists(sandbox.Private("out")));
        var output = sandbox.Put("out", "", mirror: true);
        using (var stream = File.OpenWrite(output)) stream.SetLength((128L << 20) + 1);
        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(sandbox.Mirror, default));
    }

    [Fact]
    public async Task DotnetSnapshotChecksFullBinAndDependenciesWithoutKeyingMutableObjBookkeeping()
    {
        using var sandbox = new Sandbox();
        var files = new VerifySnapshotFiles(sandbox.Root, new(VerifyToolSettings.Snapshot, Solution: "Main.slnx"), new(sandbox.Root));
        sandbox.Put("Main.slnx", "<Solution><Project Path='src/App.csproj' /></Solution>");
        sandbox.Put("src/App.csproj", "<Project Sdk='Microsoft.NET.Sdk'><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        sandbox.Put("src/App.cs", "internal sealed class App;");
        sandbox.Put(".agents/plans/notes.md", "not a build input");
        sandbox.Put("src/bin/Debug/net11.0/App.dll", "stale live output");
        sandbox.Put("src/obj/project.assets.json", "stale live intermediate");
        sandbox.Put("tests/runtime-fixture.json", "copied fixture");
        var captured = await files.CaptureAsync(sandbox.Mirror, default);
        Assert.Contains("tests/runtime-fixture.json", captured.Files.Keys);
        Assert.False(Directory.Exists(sandbox.Private(".agents")));
        Assert.False(Directory.Exists(sandbox.Private("src/bin")));
        Assert.False(Directory.Exists(sandbox.Private("src/obj")));
        sandbox.Put("src/bin/Debug/net11.0/App.dll", "new private build", mirror: true);
        sandbox.Put("src/obj/project.assets.json", "dependencies", mirror: true);
        sandbox.Put("src/obj/Debug/net11.0/App.Cache", "bookkeeping", mirror: true);
        Assert.Equal(captured.Id, (await files.InspectAsync(sandbox.Mirror, default)).Id);
        var artifacts = await files.ArtifactsAsync(sandbox.Mirror, default);
        sandbox.Put("src/obj/Debug/net11.0/App.Cache", "metadata changed", mirror: true);
        Assert.Equal(artifacts, await files.ArtifactsAsync(sandbox.Mirror, default));
        sandbox.Put("src/obj/project.assets.json", "dependencies changed", mirror: true);
        var changed = await files.ArtifactsAsync(sandbox.Mirror, default);
        Assert.NotEqual(artifacts, changed);
        sandbox.Put("src/bin/Release/net11.0/Other.dll", "still part of the bin tree", mirror: true);
        Assert.NotEqual(changed, await files.ArtifactsAsync(sandbox.Mirror, default));
        sandbox.Put("tests/bin/Injected.dll", "not a selected project's bin", mirror: true);
        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(sandbox.Mirror, default));
    }

    private sealed class Sandbox : IDisposable
    {
        internal string Root { get; } = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("verify-snapshot-source-").FullName);
        internal string Mirror { get; } = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("verify-snapshot-mirror-").FullName);

        internal string Live(string path) => Path.Combine(Root, path);
        internal string Private(string path) => Path.Combine(Mirror, path);

        internal VerifySnapshotFiles Portable(IReadOnlyList<string> inputs, IReadOnlyList<string> outputs, IReadOnlyList<string>? extraSensitive = null, IReadOnlyList<string>? exclude = null) =>
            new(Root, new(VerifyToolSettings.Snapshot, Recipe: new() { Inputs = inputs, Outputs = outputs, Exclude = exclude, Build = ["python3", "src.py"] }), new(Root, extraSensitive));

        internal string Put(string path, string value, bool mirror = false)
        {
            var full = mirror ? Private(path) : Live(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, value);
            return full;
        }

        public void Dispose()
        {
            Directory.Delete(Root, recursive: true);
            Directory.Delete(Mirror, recursive: true);
        }
    }
}
