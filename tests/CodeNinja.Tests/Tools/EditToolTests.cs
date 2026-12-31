using System.Text;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class EditToolTests : IDisposable
{
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];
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

    private static async Task<string> Edit(AIFunctionArguments args, CancellationToken cancellationToken = default) =>
        Assert.IsType<string>(await EditTool.Create().InvokeAsync(args, cancellationToken));

    private string CreateFile(string content, string name = "f.txt")
    {
        string file = Path.Combine(_dir, name);
        File.WriteAllText(file, content);
        return file;
    }

    private static async Task<string> AssertErrorLeavesFileUnchanged(string file, AIFunctionArguments args)
    {
        byte[] before = File.ReadAllBytes(file);
        string result = await Edit(args);
        Assert.StartsWith("error:", result);
        Assert.Equal(before, File.ReadAllBytes(file));
        return result;
    }

    [Fact]
    public async Task Edit_CanceledWhileWriting_LeavesTheFileUnchangedOrWhole_NeverPartial()
    {
        // A cancel racing a large edit, at several points: the call either stops before the write (the file is unchanged)
        // or the write completes; a cancellable write would leave a truncated file here.
        string original = "beta" + new string('x', 4 * 1024 * 1024);
        string edited = "BETA" + original[4..];
        string file = CreateFile(original, "large.txt");
        foreach (int delayMs in new[] { 0, 2, 5 })
        {
            File.WriteAllText(file, original);
            using var cts = new CancellationTokenSource();
            Task<string> edit = Task.Run(() => Edit(Args(file, "beta", "BETA"), cts.Token));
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

    [Theory]
    [InlineData("alpha beta gamma\n", "beta", "BETA", null, "alpha BETA gamma\n")]
    [InlineData("x = 1; x = 2; x = 3;", "x", "y", true, "y = 1; y = 2; y = 3;")]
    public async Task Edit_ReplacesTheUniqueMatch_OrEveryMatchWithReplaceAll(string content, string oldString, string newString, bool? replaceAll, string expected)
    {
        string file = CreateFile(content);

        string result = await Edit(Args(file, oldString, newString, replaceAll));

        Assert.False(result.StartsWith("error:", StringComparison.Ordinal), result);
        Assert.Equal(expected, File.ReadAllText(file));
    }

    /// <summary>The file is written as Latin-1: the same bytes as UTF-8 for the ASCII rows, invalid UTF-8 for the 'é' row.</summary>
    [Theory]
    [InlineData("a a a", "a", "b", null)]
    [InlineData("a a a", "a", "b", false)]
    [InlineData("alpha beta\n", "delta", "x", null)]
    [InlineData("Alpha\n", "alpha", "x", null)]
    [InlineData("same", "same", "same", null)]
    [InlineData("content", "", "x", null)]
    [InlineData("café x", "x", "y", null)]
    public async Task Edit_Refused_ReturnsError_FileByteIdentical(string content, string oldString, string newString, bool? replaceAll)
    {
        string file = Path.Combine(_dir, "f.txt");
        File.WriteAllBytes(file, Encoding.Latin1.GetBytes(content));

        await AssertErrorLeavesFileUnchanged(file, Args(file, oldString, newString, replaceAll));
    }

    [Fact]
    public async Task Edit_OverlappingMatchesAreNotUnique_ReplaceAllCountsOnlyActualReplacements()
    {
        const string pair = "step\nstep\n";
        string file = CreateFile(pair + "step\n");

        var error = await AssertErrorLeavesFileUnchanged(file, Args(file, pair, "done\n"));
        Assert.Contains("overlapping", error);
        Assert.Contains("replace_all", error);

        var result = await Edit(Args(file, pair, "done\n", replaceAll: true));
        Assert.Contains("(1 replacement)", result);
        Assert.Equal("done\nstep\n", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Edit_FileWithBom_KeepsBom(bool withBom)
    {
        byte[] prefix = withBom ? Bom : [];
        string file = Path.Combine(_dir, "bom.txt");
        File.WriteAllBytes(file, [.. prefix, .. "héllo world"u8.ToArray()]);

        await Edit(Args(file, "world", "there"));

        Assert.Equal([.. prefix, .. "héllo there"u8.ToArray()], File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Edit_NotFound_LfOldStringInCrlfFile_HintsAtLineEndings_FileUnchanged()
    {
        string file = CreateFile("first\r\nsecond\r\n");

        Assert.Contains("CRLF", await AssertErrorLeavesFileUnchanged(file, Args(file, "first\nsecond", "x")));
    }
}
