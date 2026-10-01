using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.CodeIntel;

public sealed class SymbolIndexCacheTests : IDisposable
{
    // Same length, so only the timestamp distinguishes the two versions.
    private const string OldSource = "def OldName():\n    pass\n";
    private const string NewSource = "def NewName():\n    pass\n";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-symcache-").FullName;
    private readonly SymbolIndex _index = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Path(string name) => System.IO.Path.Combine(_root, name);

    private static void WriteWithTime(string path, string source, DateTime lastWriteUtc)
    {
        File.WriteAllText(path, source);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
    }

    private async Task<string> NamesAsync(string path) =>
        string.Join(',', (await _index.ReadFileAsync(path, CancellationToken.None)).Select(d => d.Name));

    [Fact]
    public async Task UnchangedSettledStamp_ServesCachedDefinitionsWithoutReparsing()
    {
        var path = Path("settled.py");
        var settled = DateTime.UtcNow.AddHours(-1);
        WriteWithTime(path, OldSource, settled);
        Assert.Equal("OldName", await NamesAsync(path));

        // Rewritten with the same length and the old mtime restored: the stamp is unchanged, so the
        // stale cached definitions prove that the second call did not reparse.
        WriteWithTime(path, NewSource, settled);
        Assert.Equal("OldName", await NamesAsync(path));
    }

    [Fact]
    public async Task ChangedMtime_Reparses()
    {
        var path = Path("changed.py");
        WriteWithTime(path, OldSource, DateTime.UtcNow.AddHours(-1));
        Assert.Equal("OldName", await NamesAsync(path));

        WriteWithTime(path, NewSource, DateTime.UtcNow.AddMinutes(-30));
        Assert.Equal("NewName", await NamesAsync(path));
    }

    [Fact]
    public async Task ChangedLength_Reparses()
    {
        var path = Path("length.py");
        var settled = DateTime.UtcNow.AddHours(-1);
        WriteWithTime(path, OldSource, settled);
        Assert.Equal("OldName", await NamesAsync(path));

        WriteWithTime(path, "def LongerName():\n    pass\n", settled);
        Assert.Equal("LongerName", await NamesAsync(path));
    }

    [Fact]
    public async Task RacyMtime_IsNeverCached()
    {
        var path = Path("racy.py");
        // A future mtime can never be settled, regardless of how slowly the reads run.
        var racy = DateTime.UtcNow.AddMinutes(1);
        WriteWithTime(path, OldSource, racy);
        Assert.Equal("OldName", await NamesAsync(path));

        WriteWithTime(path, NewSource, racy);
        Assert.Equal("NewName", await NamesAsync(path));
    }

    [Fact]
    public async Task ReadFailure_EvictsEntry()
    {
        var path = Path("deleted.py");
        var settled = DateTime.UtcNow.AddHours(-1);
        WriteWithTime(path, OldSource, settled);
        Assert.Equal("OldName", await NamesAsync(path));

        File.Delete(path);
        await Assert.ThrowsAnyAsync<IOException>(() => _index.ReadFileAsync(path, CancellationToken.None));

        // Recreated with an identical stamp: only eviction makes the new content visible.
        WriteWithTime(path, NewSource, settled);
        Assert.Equal("NewName", await NamesAsync(path));
    }

    [Fact]
    public async Task ConcurrentReads_AgreeWithSingleRead()
    {
        var paths = Enumerable.Range(0, 8).Select(i => Path($"c{i}.py")).ToArray();
        foreach (var path in paths) WriteWithTime(path, OldSource, DateTime.UtcNow.AddHours(-1));

        var results = await Task.WhenAll(Enumerable.Range(0, 64)
            .Select(i => Task.Run(() => NamesAsync(paths[i % paths.Length]))));

        Assert.All(results, names => Assert.Equal("OldName", names));
    }
}
