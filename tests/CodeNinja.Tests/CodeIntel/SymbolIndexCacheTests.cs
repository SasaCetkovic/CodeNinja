using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.CodeIntel;

/// <summary>The symbol index caches a file's definitions by its settled mtime and length stamp.</summary>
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

    // Rewritten with the same length and the old mtime restored, the stamp is unchanged, so the stale cached definitions
    // prove that the second read did not reparse; a later mtime or a different length reparses.
    [Theory]
    [InlineData(NewSource, 0, "OldName")]
    [InlineData(NewSource, 30, "NewName")]
    [InlineData("def LongerName():\n    pass\n", 0, "LongerName")]
    public async Task ChangedMtime_Reparses(string rewritten, int minutesLater, string expected)
    {
        var path = Path("file.py");
        var settled = DateTime.UtcNow.AddHours(-1);
        WriteWithTime(path, OldSource, settled);
        Assert.Equal("OldName", await NamesAsync(path));

        WriteWithTime(path, rewritten, settled.AddMinutes(minutesLater));
        Assert.Equal(expected, await NamesAsync(path));
    }

    [Fact]
    public async Task ParallelReadsPreserveInputOrderAndSkipMissingAndUnsupportedFiles()
    {
        var files = Enumerable.Range(0, 50).Reverse().Select(i => Path($"sample{i:D2}.py")).ToArray();
        foreach (var file in files)
            await File.WriteAllTextAsync(file, OldSource);

        var input = files.Append(Path("missing.py")).Append(Path("ignored.txt")).ToArray();
        await File.WriteAllTextAsync(input[^1], OldSource);
        var ordered = await _index.ReadFilesAsync(input, CancellationToken.None, skipParserFailures: true);
        Assert.Equal(files, ordered.Select(d => d.FilePath));
        var sorted = await _index.BuildAsync(input.Concat(files), CancellationToken.None);
        Assert.Equal(files.Reverse(), sorted.Select(d => d.FilePath));
    }

    [Fact]
    public async Task CancelledBatchDoesNotReturnPartialResults()
    {
        using var cts = new CancellationTokenSource();
        IEnumerable<string> Paths()
        {
            yield return Path("first.py");
            cts.Cancel();
            yield return Path("last.py");
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _index.ReadFilesAsync(Paths(), cts.Token, skipParserFailures: true));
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
}
