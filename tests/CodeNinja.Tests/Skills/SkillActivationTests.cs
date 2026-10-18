using System.Text.Json;
using CodeNinja.Skills;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Skills;

/// <summary>
/// Lazy skill activation: the whole body is returned unchanged, a skill the transcript shows loaded (by the identity in
/// its result) is not read again, and a failed or canceled activation never counts as loaded.
/// </summary>
public sealed class SkillActivationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-activate-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private static readonly JsonSerializerOptions Relaxed = new(TestJson.Options) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private string Write(string name, string body, string newline = "\n")
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root, ".agents", "skills", name)).FullName;
        string path = Path.Combine(folder, "SKILL.md");
        File.WriteAllText(path, $"---{newline}name: {name}{newline}description: Test{newline}---{newline}" + body);
        return path;
    }

    private SkillCatalog Catalog() => SkillCatalog.Discover(_root, userHomeOverride: Path.Combine(_root, "home"));

    /// <summary>A transcript in which a <c>Skill</c> call that asked for <paramref name="requested"/> returned <paramref name="output"/>.</summary>
    private static List<ChatMessage> History(string output, string requested = "original", string callId = "c") =>
    [
        new(ChatRole.Assistant, [new FunctionCallContent(callId, SkillActivation.Name, new Dictionary<string, object?> { ["name"] = requested })]),
        new(ChatRole.Tool, [new FunctionResultContent(callId, output)])
    ];

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task FullBodyPreservesWhitespaceUnicodeAndWarnsWithoutTruncating(string newline)
    {
        string body = "\r\n  Žluťoučký 🥷\r\n---\r\n  \t\r\n\r\n";
        string path = Write("test", body, newline);
        var warnings = new List<string>();
        var activation = new SkillActivation(Catalog, NullLogger<SkillActivation>.Instance, () => 2, warnings.Add);
        string result = await activation.ActivateAsync("test", null, []);
        int bodyStart = result.IndexOf("\n\n", StringComparison.Ordinal) + 2;
        Assert.StartsWith("Skill activated:", result);
        Assert.Contains(JsonSerializer.Serialize(Path.GetDirectoryName(path), Relaxed), result[..bodyStart]);
        Assert.Equal(body, result[bodyStart..]);
        Assert.Contains("tools.maxResultChars", Assert.Single(warnings));
    }

    [Fact]
    public async Task SuccessfulActualIdentityDeduplicatesWithNoRereadAndOriginalRemainsAvailable()
    {
        Write("original", "A");
        string path = Write("rewritten", "B");
        var frozen = Catalog();
        var activation = new SkillActivation(() => frozen, NullLogger<SkillActivation>.Instance);
        string result = await activation.ActivateAsync("rewritten", null, []);
        File.Delete(path);
        Assert.StartsWith("Skill already loaded", await activation.ActivateAsync("rewritten", null, History(result)));
        Assert.StartsWith("Skill activated:", await activation.ActivateAsync("original", null, History(result)));
        Assert.StartsWith("Skill already loaded", await activation.ActivateAsync("rewritten", null,
            History(result).Select(message => JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!)));
    }

    [Fact]
    public async Task FailureCancellationAndMalformedFilesRemainRetryable()
    {
        string path = Write("test", "body");
        var frozen = Catalog();
        var activation = new SkillActivation(() => frozen, NullLogger<SkillActivation>.Instance);
        var failures = new List<string> { await activation.ActivateAsync("absent", null, []) };
        foreach (string invalid in new[] { "missing", "---\nname: test\n", "--- \n---\n", "---\n--- \n" })
        {
            File.WriteAllText(path, invalid);
            failures.Add(await activation.ActivateAsync("test", null, []));
        }
        File.Delete(path);
        failures.Add(await activation.ActivateAsync("test", null, []));
        Write("test", "locked");
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            failures.Add(await activation.ActivateAsync("test", null, []));
        File.WriteAllBytes(path, [0xff]);
        failures.Add(await activation.ActivateAsync("test", null, []));
        Write("test", "repaired");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        failures.Add(await activation.ActivateAsync("test", null, [], cts.Token));
        Assert.All(failures, failure => Assert.StartsWith("error:", failure));

        // None of the failed results counts as loaded: with all of them in the transcript the skill still activates.
        var transcript = failures.SelectMany((failure, index) => History(failure, "test", "c" + index)).ToList();
        string activated = await activation.ActivateAsync("test", null, transcript);
        Assert.StartsWith("Skill activated:", activated);
        Assert.EndsWith("repaired", activated);
    }
}
