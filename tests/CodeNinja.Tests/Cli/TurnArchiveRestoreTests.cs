using System.Diagnostics;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class TurnArchiveRestoreTests : IDisposable
{
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-restore-").FullName);
    private readonly SessionStore _store;
    private readonly TurnArchive _archive;
    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Recovery => Path.Combine(Sessions, "undo-recovery.json");
    private string At(string name) => Path.Combine(Project, name);

    public TurnArchiveRestoreTests()
    {
        Directory.CreateDirectory(At(".git/objects"));
        Directory.CreateDirectory(At(".git/refs"));
        File.WriteAllText(At(".git/HEAD"), "ref: refs/heads/test\n");
        var id = Guid.CreateVersion7().ToString();
        _store = SessionStore.Create(Sessions, id, () => new SessionHeader(id, Project, "test",
            PrefixHashes.Compute([], new PrefixParts("variant", "instructions"))));
        _archive = new TurnArchive(Project, _store, new SensitiveFiles(Project));
    }

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private async Task<TurnPreview> Capture(params (string Path, byte[]? Bytes)[] changes)
    {
        using var capture = await _archive.BeginAsync(0, default);
        var prompt = new ChatMessage(ChatRole.User, "work");
        PromptProvenance.RecordPrompt(prompt, 0, prompt.Text, null);
        _store.AppendUnit(new UserExchangeUnit(prompt));
        foreach (var (name, bytes) in changes)
        {
            var file = At(name);
            var observed = capture.Observe(file);
            if (bytes == null) File.Delete(file);
            else File.WriteAllBytes(file, bytes);
            Assert.NotNull(observed);
            observed();
        }
        _store.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, "done")));
        var history = _store.ReadTurns();
        await capture.CompleteAsync(history, default);
        var preview = await _archive.PreviewAsync(history, 1, 1, default);
        Assert.Empty(preview.Conflicts);
        Assert.Equal(changes.Length, preview.Targets.Count);
        return preview;
    }

    private Task Restore(TurnPreview preview, Func<CancellationToken, Task>? branch = null) =>
        _archive.RestoreAsync(_store.ReadTurns(), preview, _ => true, branch, default);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedBranchAfterRemovalRollsBackOrNamesOnlyInterveningEdit(bool interveningEdit)
    {
        byte[] added = [0, 0xff, 13, 10];
        byte[] original = [0, 1, 2];
        byte[] changed = [4, 5, 6];
        byte[] mine = [8, 9];
        File.WriteAllBytes(At("b"), original);
        File.WriteAllBytes(At("c"), original);
        var preview = await Capture(("a", added), ("b", changed), ("c", null));
        var branched = false;
        var error = await Assert.ThrowsAsync<IOException>(() => Restore(preview, _ =>
        {
            Assert.Null(TurnNode.Inspect(At("a")));
            Assert.Equal(original, File.ReadAllBytes(At("b")));
            Assert.Equal(original, File.ReadAllBytes(At("c")));
            Assert.True(File.Exists(Recovery));
            branched = true;
            if (interveningEdit) File.WriteAllBytes(At("a"), mine);
            throw new IOException("failed branch");
        }));
        Assert.True(branched, error.ToString());
        Assert.Equal(interveningEdit ? mine : added, File.ReadAllBytes(At("a")));
        Assert.Equal(changed, File.ReadAllBytes(At("b")));
        Assert.Null(TurnNode.Inspect(At("c")));
        Assert.Equal(interveningEdit, File.Exists(Recovery));
        if (!interveningEdit)
        {
            Assert.Equal("failed branch", error.Message);
            return;
        }
        Assert.Equal($"Restore failed. Unresolved: a. Recovery: {Recovery}", error.Message);
        var journal = JsonSerializer.Deserialize(File.ReadAllBytes(Recovery), CliJsonContext.Default.TurnRecovery)!;
        Assert.Equal(["a", "b", "c"], journal.Targets.Select(t => t.Path));
        Assert.Null(journal.Targets[0].Before);
        Assert.Equal(added, File.ReadAllBytes(Path.Combine(_archive.Folder, journal.Targets[0].After!.Hash + ".blob")));
    }

    [Fact]
    public async Task LongNewFilenameCanBeRecreatedAfterFailedBranch()
    {
        var name = new string('a', 240);
        byte[] added = [0xff, 0, 0xff];
        var preview = await Capture((name, added));
        var error = await Assert.ThrowsAsync<IOException>(() => Restore(preview, _ =>
        {
            Assert.Null(TurnNode.Inspect(At(name)));
            throw new IOException("failed branch");
        }));
        Assert.Equal(added, File.ReadAllBytes(At(name)));
        Assert.False(File.Exists(Recovery));
        Assert.Equal("failed branch", error.Message);
    }

    [Fact]
    public async Task RollbackDoesNotOverwriteSameLengthEditWithRestoredTimestamp()
    {
        File.WriteAllBytes(At("a"), [1, 2]);
        var preview = await Capture(("a", null));
        var error = await Assert.ThrowsAsync<IOException>(() => Restore(preview, _ =>
        {
            var modified = File.GetLastWriteTimeUtc(At("a"));
            File.WriteAllBytes(At("a"), [5, 6]);
            File.SetLastWriteTimeUtc(At("a"), modified);
            throw new IOException("failed branch");
        }));
        Assert.Equal(new byte[] { 5, 6 }, File.ReadAllBytes(At("a")));
        Assert.Equal($"Restore failed. Unresolved: a. Recovery: {Recovery}", error.Message);
        Assert.True(File.Exists(Recovery));
    }

    [Fact]
    public async Task LargePreflightReleasesHandlesAndChecksBytesAgainBeforeDeletion()
    {
        byte[] post = [0xff, 0];
        var changes = Enumerable.Range(0, 256).Select(i => (Path: $"f{i:D3}", Bytes: (byte[]?)post)).ToArray();
        var preview = await Capture(changes);
        var archive = new TurnArchive(Project, _store, new SensitiveFiles(Project))
        {
            Fault = (stage, path) =>
            {
                if (stage == "staged")
                {
                    foreach (var (name, _) in changes)
                    {
                        using var exclusive = File.Open(At(name), FileMode.Open, FileAccess.Read, FileShare.None);
                    }
                }
                if (stage != "write" || path != "f001") return;
                var modified = File.GetLastWriteTimeUtc(At(path));
                File.WriteAllBytes(At(path), [7, 8]);
                File.SetLastWriteTimeUtc(At(path), modified);
            }
        };
        await Assert.ThrowsAsync<IOException>(() => archive.RestoreAsync(_store.ReadTurns(), preview, _ => true, null, default));
        foreach (var (name, _) in changes)
            Assert.Equal(name == "f001" ? new byte[] { 7, 8 } : post, File.ReadAllBytes(At(name)));
        Assert.False(File.Exists(Recovery));
    }

    [Fact]
    public async Task WindowsRejectsLinkReplacingParentOfDeletedTarget()
    {
        if (!OperatingSystem.IsWindows()) return;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        Directory.CreateDirectory(At("sub"));
        File.WriteAllBytes(At("sub/file"), [1, 2]);
        var preview = await Capture(("a", [3, 4]), ("sub/file", null));
        Directory.Delete(At("sub"));
        Directory.CreateSymbolicLink(At("sub"), outside);
        Assert.True(TurnNode.Inspect(At("sub")) is { Directory: false, Regular: false });
        await Assert.ThrowsAsync<IOException>(() => Restore(preview));
        Assert.Empty(Directory.GetFiles(outside));
        Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(At("a")));
        Assert.False(File.Exists(Recovery));
    }

    [Fact]
    public void WindowsRejectsDeviceNamesEvenWithExtensionsOrInParents()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var name in new[] { "aux", "NUL .txt", "CON.txt", "PRN", "COM1", "com¹.txt", "LPT9", "LPT²", "CONIN$", "conout$.x", "x?", "*.ini", "a|b" })
        {
            Assert.False(WorkingTreeSnapshots.SafeRelative(name), name);
            Assert.False(WorkingTreeSnapshots.SafeRelative($"dir/{name}/x"), name);
        }
        Assert.True(WorkingTreeSnapshots.SafeRelative("auxiliary/COM10.txt"));
    }

    [Fact]
    public async Task UnsupportedWindowsAttributesStayExcluded()
    {
        if (!OperatingSystem.IsWindows()) return;
        var readOnly = At("read-only");
        File.WriteAllBytes(readOnly, [1, 2]);
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        try
        {
            var compressed = At("compressed");
            if (new DriveInfo(Project).DriveFormat == "NTFS")
            {
                File.WriteAllBytes(compressed, new byte[8192]);
                using var compact = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "compact.exe"))
                {
                    ArgumentList = { "/C", "/F", "/Q", compressed }, UseShellExecute = false
                })!;
                await compact.WaitForExitAsync();
                Assert.Equal(0, compact.ExitCode);
                Assert.True(File.GetAttributes(compressed).HasFlag(FileAttributes.Compressed));
            }
            var snapshot = await WorkingTreeSnapshots.CaptureTurnAsync(Project, new SensitiveFiles(Project), default);
            Assert.Equal("link or special file", snapshot.Tree.Excluded["read-only"]);
            if (File.Exists(compressed)) Assert.Equal("link or special file", snapshot.Tree.Excluded["compressed"]);
            Assert.Empty(snapshot.Objects);
        }
        finally { File.SetAttributes(readOnly, FileAttributes.Normal); }
    }

    [Fact]
    public async Task MetadataEditAfterConfirmationBlocksTheWholeRestore()
    {
        var preview = await Capture(("a", [1]), ("b", [2]));
        if (OperatingSystem.IsWindows())
            File.SetAttributes(At("b"), File.GetAttributes(At("b")) ^ FileAttributes.NotContentIndexed);
        else
            File.SetUnixFileMode(At("b"), File.GetUnixFileMode(At("b")) ^ UnixFileMode.UserExecute);
        var error = await Assert.ThrowsAsync<IOException>(() => Restore(preview));
        Assert.Contains("Conflict: b", error.Message);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(At("a")));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(At("b")));
        Assert.False(File.Exists(Recovery));
    }

    [Theory]
    [InlineData(FileAttributes.NotContentIndexed)]
    [InlineData(FileAttributes.Hidden)]
    public async Task WindowsRestoresSafeMetadataOnDeletedFiles(FileAttributes attributes)
    {
        if (!OperatingSystem.IsWindows()) return;
        var file = At("a");
        File.WriteAllBytes(file, [1, 2]);
        File.SetAttributes(file, attributes);
        var preview = await Capture(("a", null));
        // Windows file attributes on the private blob aren't Unix permission bits either.
        File.SetAttributes(Assert.Single(Directory.GetFiles(_archive.Folder, "*.blob")), attributes);
        await Restore(preview);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(file));
        Assert.Equal(attributes, File.GetAttributes(file) & attributes);
        Assert.False(File.Exists(Recovery));
    }
}
