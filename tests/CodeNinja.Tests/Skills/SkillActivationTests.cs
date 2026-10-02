using System.Text.Json;
using CodeNinja.Skills;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Skills;

public sealed class SkillActivationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-activate-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private string Write(string name, string body, string newline = "\n") => Write(_root, name, body, newline);

    private static string Write(string project, string name, string body, string newline)
    {
        string folder = Directory.CreateDirectory(Path.Combine(project, ".agents", "skills", name)).FullName;
        string path = Path.Combine(folder, "SKILL.md");
        File.WriteAllText(path, $"---{newline}name: {name}{newline}description: Test{newline}---{newline}" + body);
        return path;
    }
    private SkillCatalog Catalog() => SkillCatalog.Discover(_root, userHomeOverride: Path.Combine(_root, "home"));
    private static List<ChatMessage> History(string output, string requested = "original", string tool = "Skill", Exception? error = null) =>
    [
        new(ChatRole.Assistant, [new FunctionCallContent("c", tool, new Dictionary<string, object?> { ["name"] = requested })]),
        new(ChatRole.Tool, [new FunctionResultContent("c", output) { Exception = error }])
    ];

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task FullBodyPreservesWhitespaceUnicodeAndWarnsWithoutTruncating(string newline)
    {
        string body = "\r\n  Žluťoučký 🥷\r\n---\r\n  \t\r\n\r\n";
        string path = Write("test", body, newline);
        var warnings = new List<string>();
        var activation = new SkillActivation(Catalog, () => 2, warnings.Add);
        string result = await activation.ActivateAsync("test", null, []);
        Assert.StartsWith("Skill activated: \"test\"\nBase directory: " + JsonSerializer.Serialize(Path.GetDirectoryName(path), Relaxed) + "\n\n", result);
        Assert.EndsWith(body, result);
        Assert.Equal(body, result[(result.IndexOf("\n\n", StringComparison.Ordinal) + 2)..]);
        Assert.Contains("tools.maxResultChars", Assert.Single(warnings));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NonPositiveLimitAndBrokenDiagnosticsDoNotFailActivation(int limit)
    {
        Write("test", "body");
        Assert.StartsWith("Skill activated:", await new SkillActivation(Catalog, () => limit,
            _ => throw new IOException()).ActivateAsync("test", null, []));
        Assert.StartsWith("Skill activated:", await new SkillActivation(Catalog, () => 1,
            _ => throw new IOException()).ActivateAsync("test", null, []));
    }

    [Fact]
    public async Task SuccessfulActualIdentityDeduplicatesWithNoRereadAndOriginalRemainsAvailable()
    {
        Write("original", "A");
        string path = Write("rewritten", "B");
        var frozen = Catalog();
        var activation = new SkillActivation(() => frozen);
        string result = await activation.ActivateAsync("rewritten", null, []);
        File.Delete(path);
        Assert.Equal("Skill already loaded: \"rewritten\"", await activation.ActivateAsync("rewritten", null, History(result)));
        Assert.StartsWith("Skill activated: \"original\"", await activation.ActivateAsync("original", null, History(result)));
        Assert.Equal("Skill already loaded: \"rewritten\"", await activation.ActivateAsync("rewritten", null,
            History(result).Select(message => JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!)));
    }

    [Fact]
    public async Task FailureCancellationAndMalformedFilesRemainRetryable()
    {
        string path = Write("test", "body");
        var frozen = Catalog();
        var activation = new SkillActivation(() => frozen);
        Assert.StartsWith("error: unknown skill", await activation.ActivateAsync("absent", null, []));
        foreach (string invalid in new[] { "missing", "---\nname: test\n", "--- \n---\n", "---\n--- \n" })
        {
            File.WriteAllText(path, invalid);
            string failed = await activation.ActivateAsync("test", null, []);
            Assert.StartsWith("error:", failed);
            Assert.Empty(SkillActivation.LoadedIdentities(History(failed, "test")));
        }
        File.Delete(path);
        Assert.StartsWith("error:", await activation.ActivateAsync("test", null, []));
        Write("test", "locked");
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.StartsWith("error:", await activation.ActivateAsync("test", null, []));
        File.WriteAllBytes(path, [0xff]);
        Assert.StartsWith("error:", await activation.ActivateAsync("test", null, []));
        Write("test", "repaired");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal("error: cancelled", await activation.ActivateAsync("test", null, [], cts.Token));
        Assert.StartsWith("Skill activated:", await activation.ActivateAsync("test", null, []));
    }

    [Fact]
    public void ScanRequiresSuccessfulCorrelatedSkillResultAndUsesResultIdentity()
    {
        const string success = "Skill activated: \"actual\"\nBase directory: \"/skills/actual\"\n\nBody";
        Assert.Equal(["actual"], SkillActivation.LoadedIdentities(History(success)));
        Assert.Empty(SkillActivation.LoadedIdentities(History(success, tool: "Read")));
        Assert.Empty(SkillActivation.LoadedIdentities(History(success, error: new IOException())));
        Assert.Empty(SkillActivation.LoadedIdentities(History("tool call blocked: " + success)));
        Assert.Empty(SkillActivation.LoadedIdentities(History("error: " + success)));
        Assert.Empty(SkillActivation.LoadedIdentities([new ChatMessage(ChatRole.Tool, [new FunctionResultContent("unknown", success)])]));
        Assert.Empty(SkillActivation.LoadedIdentities(History("Skill activated: invalid\nBase directory: X")));
        const string legacy = "Skill activated: \"\\u0161ka\"\nBase directory: \"/x\\u0027y\"\n\nBody";
        Assert.Equal(["ška"], SkillActivation.LoadedIdentities(History(legacy)));
        Assert.Equal(["actual"], SkillActivation.LoadedIdentities(History("Skill activated: \"actual\"\nBase directory: \"/x\\u0027y\"\n\nBody")));
        var jsonHistory = History(success);
        ((FunctionResultContent)jsonHistory[1].Contents[0]).Result = JsonSerializer.SerializeToElement(success);
        Assert.Equal(["actual"], SkillActivation.LoadedIdentities(jsonHistory));
    }

    [Fact]
    public async Task NonAsciiAndQuotedPathsAndNamesStayReadableAndRecognised()
    {
        string project = Path.Combine(_root, "o'brien-Šaša");
        string path = Write(project, "test", "body", "\n");
        var activation = new SkillActivation(() => SkillCatalog.Discover(project, userHomeOverride: Path.Combine(_root, "home")));
        string result = await activation.ActivateAsync("test", null, []);
        Assert.StartsWith("Skill activated: \"test\"\nBase directory: " + JsonSerializer.Serialize(Path.GetDirectoryName(path), Relaxed) + "\n\n", result);
        Assert.Contains("o'brien-Šaša", result);
        Assert.DoesNotContain("\\u", result);
        Assert.Equal(["test"], SkillActivation.LoadedIdentities(History(result, "test")));
        Assert.Equal("error: unknown skill \"Šaša\"", await activation.ActivateAsync("Šaša", null, []));
    }

    [Fact]
    public async Task ConcurrentBatchWaitsForFinalResultAndRetriesAfterCancellation()
    {
        Write("test", "body");
        var activation = new SkillActivation(Catalog);
        var calls = Enumerable.Range(0, 3).Select(index => new FunctionCallContent(index.ToString(), "Skill",
            new Dictionary<string, object?> { ["name"] = "test" })).ToArray();
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, [.. calls]) };
        FunctionInvocationContext Context(int index) => new() { CallContent = calls[index], Messages = messages };
        var first = Context(0);
        string result = await activation.ActivateAsync("test", first, messages);
        var second = Context(1);
        var waiting = activation.ActivateAsync("test", second, messages);
        Assert.False(waiting.IsCompleted);
        activation.Complete(first, "error: cancelled");
        string retried = await waiting;
        Assert.Equal(result, retried);
        activation.Complete(second, retried);
        var third = Context(2);
        var unreadableHistory = Enumerable.Range(0, 1).Select<int, ChatMessage>(_ =>
            throw new InvalidOperationException("A loaded batch identity must bypass transcript scanning."));
        Assert.Equal("Skill already loaded: \"test\"", await activation.ActivateAsync("test", third, unreadableHistory));
        activation.Complete(third, "Skill already loaded: \"test\"");
        // The next batch has no durable result: transient state must not leak into it.
        Assert.Equal(result, await activation.ActivateAsync("test", null, []));
    }

    [Fact]
    public async Task CancellationBeforeReadContinuationDoesNotLeaveTheBatchLocked()
    {
        Write("test", "body");
        var activation = new SkillActivation(Catalog);
        var first = new FunctionCallContent("first", "Skill", new Dictionary<string, object?> { ["name"] = "test" });
        var next = new FunctionCallContent("next", "Skill", new Dictionary<string, object?> { ["name"] = "test" });
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, [first, next]) };
        var context = new FunctionInvocationContext { CallContent = first, Messages = messages };
        activation.Complete(context, "error: cancelled");
        Assert.Equal("error: cancelled", await activation.ActivateAsync("test", context, messages));
        var nextContext = new FunctionInvocationContext { CallContent = next, Messages = messages };
        string output = await activation.ActivateAsync("test", nextContext, messages).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.StartsWith("Skill activated:", output);
        activation.Complete(nextContext, output);
    }
}
