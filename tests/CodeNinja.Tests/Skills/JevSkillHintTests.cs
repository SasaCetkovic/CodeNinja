using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Jev;
using CodeNinja.Skills;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Skills;

/// <summary>
/// The <c>skill.hint</c> decision point and its hinter (FR12): only a confident fit yields a hint block, and a huge
/// prompt and catalog still fit one parseable request.
/// </summary>
public sealed class JevSkillHintTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-skill-hint-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private static JevResult Result(string? choice, double? confidence, double? fits)
    {
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal)
        {
            ["skill"] = new("choice", Choice: choice, Confidence: confidence),
            ["fits"] = new("noul", Noul: fits)
        };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
        return new JevResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }

    private static (JevDecisions Decisions, CapturingJevDiagnostics Diagnostics) Runner(IJevClient client)
    {
        var diagnostics = new CapturingJevDiagnostics();
        return (new JevDecisions(client, new JevSettings(ApiKey: "", Enabled: true), diagnostics.LoggerFor<JevDecisions>()), diagnostics);
    }

    private SkillCatalog Catalog(params (string Name, string Description)[] skills)
    {
        string project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        foreach (var (name, description) in skills)
        {
            string folder = Directory.CreateDirectory(Path.Combine(project, ".agents", "skills", name)).FullName;
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\nBODY");
        }

        return SkillCatalog.Discover(project, userHomeOverride: Path.Combine(_root, "home"), xdgConfigHomeOverride: Path.Combine(_root, "xdg"));
    }

    [Theory]
    [InlineData(0.8, "pdf", 0.8)] // a fit: the confidence is min(choice 0.9, fits 0.8)
    [InlineData(0.1, null, 0.9)] // a confident no-fit: no skill and no block, without a fallback
    public async Task ConfidentAnswer_ChoosesTheSkillOnlyWhenItFits_WithMinConfidence(double fits, string? chosen, double confidence)
    {
        var client = RecordingJevClient.Answering(Result("pdf", 0.9, fits));
        var (decisions, diagnostics) = Runner(client);

        string? block = await new JevSkillHinter(decisions).HintBlockAsync("merge these PDFs",
            Catalog(("docx", "Word."), ("pdf", "PDF.")), CancellationToken.None);

        Assert.Equal(chosen is null ? null : SkillHintPoint.ContextBlock(chosen), block);
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.Equal("skill.hint", log.Point);
        Assert.False(log.FallbackUsed);
        Assert.Equal(chosen, log.Chosen);
        Assert.Equal(confidence, log.Confidence!.Value, 10);
        Assert.Equal("jev-1.13.0", log.Model);
    }

    [Fact]
    public async Task HugePromptAndCatalog_FitOneRequest_WithParseableState()
    {
        var client = RecordingJevClient.Answering(Result("s-000", 0.9, 0.9));
        var (decisions, diagnostics) = Runner(client);
        string prompt = string.Concat(Enumerable.Repeat("ž🥷 merge ", 200_000 / 13 + 1));
        var skills = Enumerable.Range(0, 255)
            .Select(i => new SkillMetadata($"s-{i:D3}", new string('d', 1024), $"/skills/s-{i:D3}/SKILL.md"))
            .ToList();

        var decision = await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput(prompt, skills));

        Assert.Equal("s-000", decision.Value);
        var (state, questions) = Assert.Single(client.Requests);
        Assert.True(Encoding.UTF8.GetByteCount(state) + questions.Max(JevLimits.QuestionBytes) <= JevLimits.MaxStateAndQuestionBytes);
        using var doc = JsonDocument.Parse(state);
        string request = doc.RootElement.GetProperty("request").GetString()!;
        Assert.EndsWith("…", request);
        Assert.True(request.Length < prompt.Length);
        Assert.False(request.Length > 1 && char.IsHighSurrogate(request[^2]));
        Assert.Equal(255, doc.RootElement.GetProperty("skills").GetArrayLength());
        Assert.False(diagnostics.Single().FallbackUsed);
    }
}
