using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Jev;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Hooks;

/// <summary>
/// Proves the <c>hook.askBrake</c> decision point and its one-way brake (FR7, AD-8): only a confident "risky" yields a
/// deny reason, a sensitive file's other values never reach Jev, and huge input is cut to fit one request.
/// </summary>
public sealed class JevAskBrakeTests
{
    private static readonly AskBrakeInput Deploy = new("Bash", "Confirm deploy", Args(("command", "./deploy.sh --prod")));

    internal static JevResult Result(double? risky, bool include = true)
    {
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal);
        if (include) answers["risky"] = new JevAnswer("noul", Noul: risky);
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, new JsonSerializerOptions(TestJson.Options)
        {
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
        }));
        return new JevResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }

    /// <summary>Tool arguments shaped as <c>ToolInvoker</c> passes them: a dictionary of <see cref="JsonElement"/> values.</summary>
    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] values) =>
        values.ToDictionary(v => v.Key, v => (object?)JsonSerializer.SerializeToElement(v.Value, TestJson.Options));

    private static (JevDecisions Decisions, CapturingJevDiagnostics Diagnostics) Runner(IJevClient client, double? threshold = null)
    {
        var diagnostics = new CapturingJevDiagnostics();
        var settings = new JevSettings(ApiKey: "", Hook: threshold is { } t ? new JevHookSettings(new JevDecisionPointSettings(t)) : null,
            Enabled: true);
        return (new JevDecisions(client, settings, diagnostics.LoggerFor<JevDecisions>()), diagnostics);
    }

    private static void AssertWithinBudget(string state, IReadOnlyList<JevQuestion> questions) =>
        Assert.True(Encoding.UTF8.GetByteCount(state) + questions.Max(JevLimits.QuestionBytes) <= JevLimits.MaxStateAndQuestionBytes);

    private static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => [element.GetString()!],
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Strings(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
        _ => []
    };

    /// <summary>
    /// Only a confident "risky" (at or over the threshold, 0.7 unless <c>jev.hook.askBrake.threshold</c> sets it)
    /// gives a deny reason; a confident "safe" is no fallback, and a low confidence falls back to "not risky".
    /// </summary>
    [Theory]
    [InlineData(0.9, null, true, false)]
    [InlineData(0.1, null, false, false)]
    [InlineData(0.6, null, false, true)]
    [InlineData(0.9, 0.95, false, true)]
    public async Task ConfidentRisky_IsTrue_AndBrakeReturnsDenyReason(double risky, double? threshold, bool denies, bool lowConfidence)
    {
        var client = RecordingJevClient.Answering(Result(risky));
        var (decisions, diagnostics) = Runner(client, threshold);

        string? reason = await new JevAskBrake(decisions).DenyReasonAsync(Deploy, default);

        Assert.Equal(denies ? AskBrakePoint.DenyReason("Confirm deploy") : null, reason);
        var (_, questions) = Assert.Single(client.Requests);
        Assert.Equal("risky", Assert.IsType<NoulQuestion>(Assert.Single(questions)).Id);
        var log = diagnostics.Single();
        Assert.Equal("hook.askBrake", log.Point);
        Assert.Equal(denies, log.Chosen);
        Assert.Equal(lowConfidence, log.FallbackUsed);
        Assert.Equal(lowConfidence ? JevFallbackReasons.LowConfidence : null, log.FallbackReason);
        Assert.Equal("jev-1.13.0", log.Model);
    }

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "cn-ask-brake-root");

    private static string RootPath(string relative) => Path.Combine(Root, relative);

    [Fact]
    public void SensitiveFilePath_WithholdsEveryOtherTopLevelValue_KeepingNamesAndOrder()
    {
        string env = RootPath(".env");
        var point = new AskBrakePoint(new SensitiveFiles(Root));
        var request = point.BuildRequest(new AskBrakeInput("Edit", "r", Args(("old_string", "SECRET=1"), ("file_path", env),
            ("new_string", "SECRET=2"), ("replace_all", true), ("nested", new { deep = "SECRET" }), ("none", null))));

        Assert.DoesNotContain("SECRET", request.State);
        using var doc = JsonDocument.Parse(request.State);
        var input = doc.RootElement.GetProperty("input");
        Assert.Equal(["old_string", "file_path", "new_string", "replace_all", "nested", "none"],
            input.EnumerateObject().Select(p => p.Name));
        Assert.Equal(env, input.GetProperty("file_path").GetString());
        // Every other value, whatever its type, becomes the same placeholder string.
        var others = input.EnumerateObject().Where(p => p.Name != "file_path").Select(p => p.Value).ToList();
        Assert.All(others, value => Assert.Equal(JsonValueKind.String, value.ValueKind));
        Assert.Single(others.Select(value => value.GetString()).Distinct());
    }

    [Fact]
    public async Task Brake_SendsTheWithheldInput_WithTheConfiguredMatcher()
    {
        var client = RecordingJevClient.Answering(Result(0.1));
        var (decisions, _) = Runner(client);
        var brake = new JevAskBrake(decisions, new SensitiveFiles(Root, ["*.secret"]));

        Assert.Null(await brake.DenyReasonAsync(new AskBrakeInput("Write", "Confirm write",
            Args(("file_path", RootPath("creds.secret")), ("content", "TOKEN=abc"))), default));

        var (state, _) = Assert.Single(client.Requests);
        Assert.DoesNotContain("TOKEN", state);
        using var doc = JsonDocument.Parse(state);
        Assert.Equal(RootPath("creds.secret"), doc.RootElement.GetProperty("input").GetProperty("file_path").GetString());
    }

    [Fact]
    public async Task HugeContent_IsCutToTheFirstCap_InOneRequest()
    {
        var client = RecordingJevClient.Answering(Result(0.9));
        var (decisions, _) = Runner(client);
        var brake = new JevAskBrake(decisions);

        // One huge string is cut at the first cap; the other values stay whole.
        await brake.DenyReasonAsync(new AskBrakeInput("Write", "r",
            Args(("file_path", "/p/a.txt"), ("content", new string('x', 200_000)))), default);

        var (state, questions) = Assert.Single(client.Requests);
        AssertWithinBudget(state, questions);
        using (var doc = JsonDocument.Parse(state))
        {
            var input = doc.RootElement.GetProperty("input");
            Assert.Equal("/p/a.txt", input.GetProperty("file_path").GetString());
            string content = input.GetProperty("content").GetString()!;
            Assert.InRange(content.Length, 1_000, 10_000);
            Assert.StartsWith("xxxx", content, StringComparison.Ordinal);
        }

        // Twenty 10 KB strings: the cap shrinks until the state fits, and every string is cut alike.
        var values = Enumerable.Range(0, 20).Select(i => ($"k{i:D2}", (object?)new string('x', 10_000))).ToArray();
        await brake.DenyReasonAsync(new AskBrakeInput("Write", "r", Args(values)), default);

        var (manyState, manyQuestions) = client.Requests[1];
        AssertWithinBudget(manyState, manyQuestions);
        using var many = JsonDocument.Parse(manyState);
        var strings = Strings(many.RootElement.GetProperty("input")).ToList();
        Assert.Equal(20, strings.Count);
        Assert.Single(strings.Distinct());
        Assert.InRange(strings[0].Length, 1, 9_999);
    }
}
