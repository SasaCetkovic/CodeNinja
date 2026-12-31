using CodeNinja.Cli;
using CodeNinja.Config;

namespace CodeNinja.Tests.Cli;

public sealed class VerifyRecipeHardLinkTests : IDisposable
{
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("verify-recipe-links-").FullName);
    private string Checkout => Path.Combine(_root, "checkout");
    private string Mirror => Path.Combine(_root, "mirror");
    private string Artifact => Path.Combine(Mirror, "target", "debug", "example");
    private string Alias => Path.Combine(Mirror, "target", "debug", "deps", "example-123");

    public VerifyRecipeHardLinkTests()
    {
        Directory.CreateDirectory(Checkout);
        File.WriteAllText(Path.Combine(Checkout, "Cargo.toml"), "source");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Mirror);
        else Directory.CreateDirectory(Mirror, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task InferredArtifactsAcceptPrivateHardLinksAndDetectChangedBytes()
    {
        var files = Recipe();
        var source = await files.CaptureAsync(Mirror, default);
        PutHardLinkedArtifacts();

        Assert.Equal(source.Id, (await files.InspectAsync(Mirror, default)).Id);
        var artifacts = await files.ArtifactsAsync(Mirror, default);
        Assert.NotEmpty(artifacts);
        Assert.Equal(artifacts, await files.ArtifactsAsync(Mirror, default));

        var written = File.GetLastWriteTimeUtc(Artifact);
        File.WriteAllText(Alias, "changed");
        File.SetLastWriteTimeUtc(Artifact, written);
        Assert.Equal("changed", File.ReadAllText(Artifact));
        Assert.NotEqual(artifacts, await files.ArtifactsAsync(Mirror, default));
    }

    [Fact]
    public async Task InferredArtifactsRejectAnUnobservedThirdAliasInTheCheckout()
    {
        var files = Recipe();
        await files.CaptureAsync(Mirror, default);
        PutHardLinkedArtifacts();
        File.CreateHardLink(Path.Combine(Checkout, "outside"), Artifact);

        var error = await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(Mirror, default));
        Assert.Contains("aliases outside the observed generated outputs", error.Message);
        await Assert.ThrowsAsync<IOException>(() => files.InspectAsync(Mirror, default));
    }

    [Fact]
    public async Task InferredArtifactsRejectAnAliasOfCopiedSourceEvenInsideTheMirror()
    {
        var files = Recipe();
        await files.CaptureAsync(Mirror, default);
        Directory.CreateDirectory(Path.GetDirectoryName(Artifact)!);
        File.CreateHardLink(Artifact, Path.Combine(Mirror, "Cargo.toml"));

        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(Mirror, default));
        await Assert.ThrowsAsync<IOException>(() => files.InspectAsync(Mirror, default));
    }

    [Fact]
    public async Task DeclaredOutputsStillRejectHardLinksBetweenGeneratedPaths()
    {
        var files = Recipe(["target"]);
        await files.CaptureAsync(Mirror, default);
        PutHardLinkedArtifacts();

        await Assert.ThrowsAsync<IOException>(() => files.ArtifactsAsync(Mirror, default));
        await Assert.ThrowsAsync<IOException>(() => files.InspectAsync(Mirror, default));
    }

    private VerifySnapshotFiles Recipe(IReadOnlyList<string>? outputs = null) => new(Checkout,
        new(VerifyToolSettings.Snapshot, Recipe: new() { Build = ["cargo", "build", "--offline"], Outputs = outputs ?? [] }), new(Checkout));

    private void PutHardLinkedArtifacts()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Alias)!);
        File.WriteAllText(Artifact, "example");
        File.CreateHardLink(Alias, Artifact);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
