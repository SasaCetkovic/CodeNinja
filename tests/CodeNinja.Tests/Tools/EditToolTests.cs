using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class EditToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cn-edit-" + Guid.NewGuid().ToString("N"));

    public EditToolTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static AIFunctionArguments Args(string file, string oldString, string newString, bool? replaceAll = null)
    {
        var args = new AIFunctionArguments
        {
            ["file_path"] = file,
            ["old_string"] = oldString,
            ["new_string"] = newString
        };
        if (replaceAll.HasValue) args["replace_all"] = replaceAll.Value;
        return args;
    }

    private string CreateFile(string content, string name = "f.txt")
    {
        string file = Path.Combine(_dir, name);
        File.WriteAllText(file, content);
        return file;
    }

    private static async Task AssertErrorLeavesFileUnchanged(string file, AIFunctionArguments args, string expected)
    {
        byte[] before = File.ReadAllBytes(file);
        string result = await EditTool.ExecuteAsync(args, CancellationToken.None);
        Assert.Equal(expected, result);
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Edit_CancelledBeforeTheWrite_LeavesTheFileUnchanged()
    {
        string file = CreateFile("alpha beta gamma\n");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EditTool.ExecuteAsync(Args(file, "beta", "BETA"), cancelled.Token));

        Assert.Equal("alpha beta gamma\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task Edit_CancelledWhileWriting_LeavesTheFileUnchangedOrWhole_NeverPartial()
    {
        // A cancel racing a large edit, at several points: the call either stops before the write (the file is unchanged)
        // or the write completes; a cancellable write would leave a truncated file here.
        string original = "beta" + new string('x', 16 * 1024 * 1024);
        string edited = "BETA" + original[4..];
        string file = CreateFile(original, "large.txt");
        foreach (int delayMs in new[] { 0, 1, 2, 5, 10, 20 })
        {
            File.WriteAllText(file, original);
            using var cts = new CancellationTokenSource();
            Task<string> edit = Task.Run(() => EditTool.ExecuteAsync(Args(file, "beta", "BETA"), cts.Token));
            cts.CancelAfter(delayMs);
            try
            {
                await edit;
            }
            catch (OperationCanceledException)
            {
            }

            string after = File.ReadAllText(file);
            Assert.True(after == original || after == edited,
                $"partial file after a cancel at {delayMs} ms: {after.Length} chars");
        }
    }

    [Fact]
    public async Task Edit_UniqueMatch_ReplacesOnce()
    {
        string file = CreateFile("alpha beta gamma\n");

        string result = await EditTool.ExecuteAsync(Args(file, "beta", "BETA"), CancellationToken.None);

        Assert.Equal($"The file {file} has been updated (1 replacement).", result);
        Assert.Equal("alpha BETA gamma\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task Edit_ReplaceAll_ReplacesEveryOccurrence()
    {
        string file = CreateFile("x = 1; x = 2; x = 3;");

        string result = await EditTool.ExecuteAsync(Args(file, "x", "y", replaceAll: true), CancellationToken.None);

        Assert.Equal($"The file {file} has been updated (3 replacements).", result);
        Assert.Equal("y = 1; y = 2; y = 3;", File.ReadAllText(file));
    }

    [Fact]
    public async Task Edit_NotFound_ReturnsError_FileUnchanged()
    {
        string file = CreateFile("alpha beta\n");
        await AssertErrorLeavesFileUnchanged(file, Args(file, "delta", "x"), $"error: old_string not found in {file}");
    }

    [Fact]
    public async Task Edit_NotFound_IsOrdinalAndCaseSensitive()
    {
        string file = CreateFile("Alpha\n");
        await AssertErrorLeavesFileUnchanged(file, Args(file, "alpha", "x"), $"error: old_string not found in {file}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task Edit_Ambiguous_WithoutReplaceAll_ReturnsError_FileUnchanged(bool? replaceAll)
    {
        string file = CreateFile("a a a");
        await AssertErrorLeavesFileUnchanged(file, Args(file, "a", "b", replaceAll),
            $"error: old_string found 3 times in {file}; set replace_all to true or include more surrounding context to make it unique");
    }

    [Fact]
    public async Task Edit_IdenticalStrings_ReturnsError_FileUnchanged()
    {
        string file = CreateFile("same");
        await AssertErrorLeavesFileUnchanged(file, Args(file, "same", "same"), "error: old_string and new_string are identical");
    }

    [Fact]
    public async Task Edit_EmptyOldString_ReturnsError_FileUnchanged()
    {
        string file = CreateFile("content");
        await AssertErrorLeavesFileUnchanged(file, Args(file, "", "x"), "error: old_string must not be empty");
    }

    [Fact]
    public async Task Edit_MissingFile_ReturnsError_AndCreatesNothing()
    {
        string file = Path.Combine(_dir, "missing.txt");

        string result = await EditTool.ExecuteAsync(Args(file, "a", "b"), CancellationToken.None);

        Assert.Equal($"error: file not found: {file}", result);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Edit_Directory_ReturnsError()
    {
        string sub = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(sub);

        string result = await EditTool.ExecuteAsync(Args(sub, "a", "b"), CancellationToken.None);

        Assert.Equal($"error: {sub} is a directory", result);
        Assert.True(Directory.Exists(sub));
    }

    [Fact]
    public async Task Edit_RelativePath_ReturnsError()
    {
        string result = await EditTool.ExecuteAsync(Args("rel.txt", "a", "b"), CancellationToken.None);

        Assert.Equal("error: file_path must be an absolute path", result);
    }

    [Fact]
    public async Task Edit_FileWithBom_KeepsBom()
    {
        string file = Path.Combine(_dir, "bom.txt");
        File.WriteAllBytes(file, [0xEF, 0xBB, 0xBF, .. "hello world"u8.ToArray()]);

        string result = await EditTool.ExecuteAsync(Args(file, "world", "there"), CancellationToken.None);

        Assert.Equal($"The file {file} has been updated (1 replacement).", result);
        Assert.Equal([0xEF, 0xBB, 0xBF, .. "hello there"u8.ToArray()], File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Edit_FileWithoutBom_DoesNotAddOne()
    {
        string file = Path.Combine(_dir, "nobom.txt");
        File.WriteAllBytes(file, "héllo"u8.ToArray());

        await EditTool.ExecuteAsync(Args(file, "llo", "LLO"), CancellationToken.None);

        Assert.Equal("héLLO"u8.ToArray(), File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Edit_InvalidUtf8File_ReturnsError_FileByteIdentical()
    {
        string file = Path.Combine(_dir, "latin1.txt");
        File.WriteAllBytes(file, [(byte)'c', (byte)'a', (byte)'f', 0xE9, (byte)' ', (byte)'x']);

        await AssertErrorLeavesFileUnchanged(file, Args(file, "x", "y"), $"error: {file} is not valid UTF-8 text");
    }

    [Fact]
    public async Task Edit_NotFound_LfOldStringInCrlfFile_HintsAtLineEndings_FileUnchanged()
    {
        string file = CreateFile("first\r\nsecond\r\n");

        await AssertErrorLeavesFileUnchanged(file, Args(file, "first\nsecond", "x"),
            $"error: old_string not found in {file} (the file uses CRLF line endings; use \\r\\n line breaks in old_string)");
    }
}
