using System.Text;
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

    [Theory]
    [InlineData("utf-8", 8191)]
    [InlineData("utf-16", 8191)]
    [InlineData("utf-16BE", 31)]
    [InlineData("utf-32", 31)]
    [InlineData("utf-8", 150000)]
    public async Task PooledAndLargeFilesKeepBomDecodingAndUtf16Ranges(string encoding, int offset)
    {
        var path = Path("names.json");
        var source = "{\r\n" + new string(' ', offset - 4) + "\"😀café\": 1}";
        await File.WriteAllTextAsync(path, source, Encoding.GetEncoding(encoding));
        var definition = Assert.Single(await _index.ReadFileAsync(path, CancellationToken.None));
        Assert.Equal("😀café", definition.Name);
        Assert.Equal(new SourceLocation(offset, 1, offset - 3), definition.NameRange.Start);
        Assert.Equal(offset + definition.Name.Length, definition.NameRange.End.Offset);
    }

    [Fact]
    public async Task PooledReadsOnlyParseThePopulatedSliceAndKeepNamesAfterReuse()
    {
        var first = Path("first.py");
        var second = Path("second.py");
        await File.WriteAllTextAsync(first, OldSource);
        await File.WriteAllTextAsync(second, NewSource);
        var original = Assert.Single(await _index.ReadFileAsync(first, CancellationToken.None));
        Assert.Equal("NewName", await NamesAsync(second));
        await File.WriteAllTextAsync(second, "");
        Assert.Empty(await _index.ReadFileAsync(second, CancellationToken.None));
        Assert.Equal("OldName", original.Name);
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

    [Search.SymlinkFact]
    public async Task SettledFileLink_ReflectsEditsAndDeletionOfItsTarget()
    {
        var target = Path("original.py");
        var alias = Path("alias.py");
        var settled = DateTime.UtcNow.AddHours(-1);
        WriteWithTime(target, OldSource, settled);
        File.CreateSymbolicLink(alias, target).LastWriteTimeUtc = settled;
        var first = Assert.Single(await _index.ReadFileAsync(alias, CancellationToken.None));
        Assert.Equal(alias, first.FilePath);
        Assert.Equal("OldName", first.Name);

        WriteWithTime(target, NewSource, settled.AddMinutes(1));
        Assert.Equal("NewName", await NamesAsync(alias));
        File.Delete(target);
        await Assert.ThrowsAnyAsync<IOException>(() => NamesAsync(alias));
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
