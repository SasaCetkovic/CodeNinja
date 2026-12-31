using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class VerifyMirrorTests
{
    [Fact]
    public void CreatesDistinctEmptyCanonicalDirectoriesOutsideCheckout()
    {
        using var sandbox = new Sandbox();
        var first = sandbox.CreateMirror();
        var second = sandbox.CreateMirror();
        Assert.NotEqual(first.Root, second.Root);
        foreach (var mirror in new[] { first, second })
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(mirror.Root));
            Assert.Equal(ProjectTrust.Canonical(mirror.Root), mirror.Root);
            Assert.Null(ProjectPaths.TryRelative(sandbox.Checkout, mirror.Root));
            if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)448, File.GetUnixFileMode(mirror.Root));
            File.WriteAllText(Path.Combine(mirror.Root, "artifact"), "not empty now");
            mirror.Check();
        }
    }

    [Fact]
    public void RejectsTempFolderInsideCheckoutBeforeCreatingAnything()
    {
        Assert.Throws<IOException>(() => VerifyMirror.Create(Path.GetTempPath()));
        if (OperatingSystem.IsWindows()) return;

        using var sandbox = new Sandbox();
        var inside = Directory.CreateDirectory(Path.Combine(sandbox.Checkout, "temp"));
        var old = Environment.GetEnvironmentVariable("TMPDIR");
        try
        {
            Environment.SetEnvironmentVariable("TMPDIR", inside.FullName);
            Assert.Throws<IOException>(() => VerifyMirror.Create(sandbox.Checkout));
            Assert.Empty(inside.EnumerateFileSystemInfos());
        }
        finally { Environment.SetEnvironmentVariable("TMPDIR", old); }
    }

    [Fact]
    public void RefusesToDeleteAReplacementDirectory()
    {
        using var sandbox = new Sandbox();
        var mirror = sandbox.CreateMirror();
        var original = mirror.Root + "-original";
        Directory.Move(mirror.Root, original);
        try
        {
            Directory.CreateDirectory(mirror.Root);
            var sentinel = Path.Combine(mirror.Root, "keep");
            File.WriteAllText(sentinel, "replacement");
            Assert.Throws<IOException>(mirror.Check);
            Assert.Throws<IOException>(mirror.Delete);
            Assert.Equal("replacement", File.ReadAllText(sentinel));
        }
        finally
        {
            if (Directory.Exists(mirror.Root)) Directory.Delete(mirror.Root, recursive: true);
            Directory.Move(original, mirror.Root);
        }
    }

    [SymlinkFact]
    public void RefusesAnAliasedRootEvenWhenTheLinkResolvesToTheOriginalDirectory()
    {
        using var sandbox = new Sandbox();
        var mirror = sandbox.CreateMirror();
        var original = mirror.Root + "-original";
        var sentinel = Path.Combine(mirror.Root, "keep");
        File.WriteAllText(sentinel, "original");
        Directory.Move(mirror.Root, original);
        try
        {
            Directory.CreateSymbolicLink(mirror.Root, original);
            Assert.Throws<IOException>(mirror.Check);
            Assert.Throws<IOException>(mirror.Delete);
            Assert.Equal("original", File.ReadAllText(sentinel));
        }
        finally
        {
            if (Directory.Exists(mirror.Root)) Directory.Delete(mirror.Root);
            Directory.Move(original, mirror.Root);
        }
    }

    [SymlinkFact]
    public void DeleteUnlinksChildrenWithoutTouchingExternalTargets()
    {
        using var sandbox = new Sandbox();
        var mirror = sandbox.CreateMirror();
        var sentinel = Path.Combine(sandbox.Checkout, "keep");
        File.WriteAllText(sentinel, "checkout");
        Directory.CreateSymbolicLink(Path.Combine(mirror.Root, "dir-link"), sandbox.Checkout);
        File.CreateSymbolicLink(Path.Combine(mirror.Root, "file-link"), sentinel);
        File.CreateSymbolicLink(Path.Combine(mirror.Root, "dangling-link"), Path.Combine(sandbox.Checkout, "missing"));
        mirror.Delete();
        Assert.False(Directory.Exists(mirror.Root));
        Assert.Equal("checkout", File.ReadAllText(sentinel));
    }

    [Fact]
    public void DeleteHandlesReadOnlyCopiedDirectoriesAndIsIdempotent()
    {
        using var sandbox = new Sandbox();
        var mirror = sandbox.CreateMirror();
        var input = Path.Combine(mirror.Root, "input");
        var nested = Directory.CreateDirectory(Path.Combine(input, "nested")).FullName;
        var payload = Path.Combine(nested, "payload");
        File.WriteAllText(payload, "copied");
        if (OperatingSystem.IsWindows()) File.SetAttributes(payload, FileAttributes.ReadOnly);
        else
        {
            const UnixFileMode readOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
            File.SetUnixFileMode(nested, readOnly);
            File.SetUnixFileMode(input, readOnly);
        }
        try
        {
            mirror.Delete();
            mirror.Delete();
            Assert.False(Directory.Exists(mirror.Root));
            Assert.Throws<IOException>(mirror.Check);
        }
        finally
        {
            if (OperatingSystem.IsWindows() && File.Exists(payload)) File.SetAttributes(payload, FileAttributes.Normal);
        }
    }

    [Fact]
    public void WindowsReadOnlyHardLinkIsNeverModified()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var sandbox = new Sandbox();
        var mirror = sandbox.CreateMirror();
        var target = Path.Combine(sandbox.Checkout, "keep");
        var link = Path.Combine(mirror.Root, "link");
        File.WriteAllText(target, "checkout");
        File.CreateHardLink(link, target);
        File.SetAttributes(target, FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<IOException>(mirror.Delete);
            Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal("checkout", File.ReadAllText(target));
        }
        finally { File.SetAttributes(target, FileAttributes.Normal); }
    }

    [Fact]
    public void DeletesAnAlreadyMissingMirrorWithoutClaimingFutureEntriesAtItsPath()
    {
        using var sandbox = new Sandbox();
        var mirror = sandbox.CreateMirror();
        Directory.Delete(mirror.Root);
        mirror.Delete();
        Directory.CreateDirectory(mirror.Root);
        try
        {
            mirror.Delete();
            Assert.True(Directory.Exists(mirror.Root));
        }
        finally { Directory.Delete(mirror.Root); }
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly List<VerifyMirror> _mirrors = [];
        internal string Checkout { get; } = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("verify-checkout-").FullName);

        internal VerifyMirror CreateMirror()
        {
            var mirror = VerifyMirror.Create(Checkout);
            _mirrors.Add(mirror);
            return mirror;
        }

        public void Dispose()
        {
            foreach (var mirror in _mirrors) mirror.Delete();
            Directory.Delete(Checkout, recursive: true);
        }
    }
}
