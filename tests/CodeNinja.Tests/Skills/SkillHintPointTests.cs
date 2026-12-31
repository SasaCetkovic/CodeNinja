using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Skills;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Skills;

/// <summary>
/// The <c>skill.hint</c> decision point and its hinter (FR12): only a confident fit yields a hint block, and a huge
/// prompt and catalog still fit one parseable request.
/// </summary>
public sealed class SkillHintPointTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-skill-hint-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private static DecisionResult Result(string? choice, double? confidence, double? fits)
    {
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal)
        {
            ["skill"] = new("choice", Choice: choice, Confidence: confidence),
            ["fits"] = new("noul", Noul: fits)
        };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
        return new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }

    private static (DecisionRunner Decisions, CapturingJevDiagnostics Diagnostics) Runner(IDecisionEngine client)
    {
        var diagnostics = new CapturingJevDiagnostics();
        return (new DecisionRunner(client, new JevSettings(ApiKey: "", Enabled: true), diagnostics.LoggerFor<DecisionRunner>(), TimeProvider.System), diagnostics);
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

    /// <summary>
    /// The fits noul goes on the choice's scale, |2p - 1|: a fit is min(choice confidence, 2p - 1), a no-fit 1 - 2p, and
    /// either below the threshold (0.7) falls back.
    /// </summary>
    [Theory]
    [InlineData(0.9, "pdf", 0.8, false)] // a fit: min(choice 0.9, 2 * 0.9 - 1)
    [InlineData(0.99, "pdf", 0.9, false)] // a fit only as sure as the pick: min(choice 0.9, 0.98)
    [InlineData(0.1, null, 0.8, false)] // a confident no-fit: no skill and no block, without a fallback
    [InlineData(0.8, null, 0.6, true)] // p 0.8 is only 0.6 on the choice scale: low confidence
    [InlineData(0.25, null, 0.5, true)] // a no-fit at p 0.25 is only 0.5 sure
    public async Task ConfidentAnswer_ChoosesTheSkillOnlyWhenItFits_OnTheChoiceScale(double fits, string? chosen, double confidence,
        bool lowConfidence)
    {
        var client = RecordingDecisionEngine.Answering(Result("pdf", 0.9, fits));
        var (decisions, diagnostics) = Runner(client);

        string? block = await new SkillHinter(decisions).HintBlockAsync("merge these PDFs",
            Catalog(("docx", "Word."), ("pdf", "PDF.")), CancellationToken.None);

        Assert.Equal(chosen is null ? null : SkillHintPoint.ContextBlock(chosen), block);
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.Equal("skill.hint", log.Point);
        Assert.Equal(lowConfidence, log.FallbackUsed);
        Assert.Equal(lowConfidence ? DecisionFallbackReasons.LowConfidence : null, log.FallbackReason);
        Assert.Equal(chosen, log.Chosen?.GetString());
        Assert.Equal(confidence, log.Confidence!.Value, 10);
        Assert.Equal("jev-1.13.0", log.Model);
    }

    [Fact]
    public async Task HugePromptAndCatalog_FitOneRequest_WithParseableState()
    {
        var client = RecordingDecisionEngine.Answering(Result("s-000", 0.9, 0.9));
        var (decisions, diagnostics) = Runner(client);
        string prompt = string.Concat(Enumerable.Repeat("ž🥷 merge ", 200_000 / 13 + 1));
        var skills = Enumerable.Range(0, 255)
            .Select(i => new SkillMetadata($"s-{i:D3}", new string('d', 1024), $"/skills/s-{i:D3}/SKILL.md"))
            .ToList();

        var decision = await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput(prompt, skills), CancellationToken.None);

        Assert.Equal("s-000", decision.Value);
        var (state, questions) = Assert.Single(client.Requests);
        Assert.True(Encoding.UTF8.GetByteCount(state) + questions.Max(DecisionLimits.QuestionBytes) <= DecisionLimits.MaxStateAndQuestionBytes);
        using var doc = JsonDocument.Parse(state);
        string request = doc.RootElement.GetProperty("request").GetString()!;
        Assert.EndsWith("…", request);
        Assert.True(request.Length < prompt.Length);
        Assert.False(request.Length > 1 && char.IsHighSurrogate(request[^2]));
        Assert.Equal(255, doc.RootElement.GetProperty("skills").GetArrayLength());
        Assert.False(diagnostics.Single().FallbackUsed);
    }

    [Fact]
    public void EscapedPrompt_KeepsTheStateStructuredAndAllSkillNamesIntact()
    {
        var skills = LongNamedSkills(35);
        var prompt = "Explain " + string.Concat(Enumerable.Repeat("\"a\"", 3000));
        var request = new SkillHintPoint().BuildRequest(new SkillHintInput(prompt, skills));

        // The serialized excess exceeds the original prompt's raw byte count, but a shorter prefix still fits.
        var state = DecisionLimits.Enforce(request).State;
        Assert.True(state.IsObject);
        using var doc = JsonDocument.Parse(state.ToWireText());
        string shortened = doc.RootElement.GetProperty("request").GetString()!;
        Assert.StartsWith("Explain ", shortened);
        Assert.EndsWith(SkillHintPoint.Ellipsis, shortened);
        Assert.Equal(skills.Select(s => s.Name), doc.RootElement.GetProperty("skills").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task SkillNamesAloneExceedBudget_FallsBackWithoutSendingAPartialCatalog()
    {
        var skills = LongNamedSkills(64);
        var client = RecordingDecisionEngine.Answering(Result(skills[0].Name, 0.9, 0.9));
        var (decisions, diagnostics) = Runner(client);

        var decision = await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput("merge these PDFs", skills), CancellationToken.None);

        Assert.Empty(client.Requests);
        Assert.Null(decision.Value);
        Assert.Equal(DecisionFallbackReasons.InvalidRequest, diagnostics.Single().FallbackReason);
    }

    private static SkillMetadata[] LongNamedSkills(int length) => Enumerable.Range(0, DecisionLimits.MaxChoiceOptions)
        .Select(i => new SkillMetadata($"skill-{i:D3}".PadRight(length, 'x'), "Description", $"/skills/{i}/SKILL.md"))
        .ToArray();

    /// <summary>The wire text: fields named in backticks, and a choice whose options carry null descriptions (the state has them).</summary>
    [Fact]
    public void BuildRequest_NamesFieldsInBackticks_AndSendsNullOptionDescriptions()
    {
        var request = new SkillHintPoint().BuildRequest(new SkillHintInput("merge these PDFs",
            [new SkillMetadata("docx", "Word.", "/s/docx/SKILL.md"), new SkillMetadata("pdf", "PDF.", "/s/pdf/SKILL.md")]));

        const string preamble = "The state holds a developer's request to a coding agent (`request`) and the agent's available " +
                                "skills (`skills`), each with a `name` and a `description`.";
        var choice = Assert.IsType<ChoiceQuestion>(request.Questions[0]);
        Assert.Equal(preamble + " Pick the skill that best fits the request.", choice.Instructions);
        Assert.Equal(["docx", "pdf"], choice.Options.Keys);
        Assert.All(choice.Options.Values, Assert.Null);
        Assert.StartsWith(preamble + " ", request.Questions[1].Instructions, StringComparison.Ordinal);
        // On the wire a null description is JSON null.
        Assert.EndsWith(""" Pick the skill that best fits the request.","criteria":{"docx":null,"pdf":null}}""",
            JsonSerializer.Serialize(choice.ToWire(), DecisionsJsonContext.Wire.DecisionQuestionWire), StringComparison.Ordinal);
    }
}
