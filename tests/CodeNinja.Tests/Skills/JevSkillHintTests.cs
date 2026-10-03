using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Jev;
using CodeNinja.Skills;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Skills;

/// <summary>Proves the <c>skill.hint</c> decision point and its hinter (FR12).</summary>
public sealed class JevSkillHintTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-skill-hint-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private const string PdfBlock =
        "<cn-context kind=\"skill-hint\">The \"pdf\" skill looks relevant to this request; activate it with the Skill tool if it applies.</cn-context>";

    private static readonly IReadOnlyList<SkillMetadata> Skills =
    [
        new("docx", "Create and edit Word documents.", "/skills/docx/SKILL.md"),
        new("pdf", "Merge, split and\n  fill PDF\tfiles.\r\n", "/skills/pdf/SKILL.md")
    ];

    private static JevResult Result(string? choice, double? confidence, double? fits, bool includeSkill = true, bool includeFits = true)
    {
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal);
        if (includeSkill) answers["skill"] = new JevAnswer("choice", Choice: choice, Confidence: confidence);
        if (includeFits) answers["fits"] = new JevAnswer("noul", Noul: fits);
        // Named literals let NaN answers round-trip into the raw (logged) answers.
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, new JsonSerializerOptions
        {
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
        }));
        return new JevResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }

    private static (JevDecisions Decisions, CapturingJevDiagnostics Diagnostics) Runner(IJevClient client, double? threshold = null)
    {
        var diagnostics = new CapturingJevDiagnostics();
        var settings = new JevSettings(ApiKey: "", Skill: threshold is { } t ? new JevSkillSettings(new JevDecisionPointSettings(t)) : null,
            Enabled: true);
        return (new JevDecisions(client, settings, diagnostics), diagnostics);
    }

    private SkillCatalog Catalog(params (string Name, string Description)[] skills)
    {
        string project = Directory.CreateDirectory(Path.Combine(_root, "project-" + Guid.NewGuid().ToString("N"))).FullName;
        foreach (var (name, description) in skills)
        {
            string folder = Directory.CreateDirectory(Path.Combine(project, ".agents", "skills", name)).FullName;
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\nBODY");
        }

        return SkillCatalog.Discover(project, userHomeOverride: Path.Combine(_root, "home"), xdgConfigHomeOverride: Path.Combine(_root, "xdg"));
    }

    private static List<SkillMetadata> ManySkills(int count, Func<int, string> name, int descriptionChars) =>
        Enumerable.Range(0, count)
            .Select(i => new SkillMetadata(name(i), new string('d', descriptionChars), $"/skills/{name(i)}/SKILL.md"))
            .ToList();

    [Fact]
    public async Task ConfidentFit_ChoosesSkill_WithMinConfidence_AndHinterReturnsExactBlock()
    {
        var client = RecordingJevClient.Answering(Result("pdf", 0.9, 0.8));
        var (decisions, diagnostics) = Runner(client);

        var decision = await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput("merge these PDFs", Skills));

        Assert.Equal("pdf", decision.Value);
        Assert.Equal(0.8, decision.Confidence);
        Assert.False(decision.FallbackUsed);
        var log = diagnostics.Single();
        Assert.Equal("skill.hint", log.Point);
        Assert.False(log.FallbackUsed);
        Assert.Equal("pdf", log.Chosen);
        Assert.Equal(0.8, log.Confidence);
        Assert.Equal("jev-1.13.0", log.Model);

        var hinter = new JevSkillHinter(Runner(client).Decisions);
        Assert.Equal(PdfBlock, await hinter.HintBlockAsync("merge these PDFs", Catalog(("docx", "Word."), ("pdf", "PDF.")), default));
    }

    [Fact]
    public void ContextBlock_IsTheExactOneLineHint()
    {
        Assert.Equal(PdfBlock, SkillHintPoint.ContextBlock("pdf"));
        Assert.DoesNotContain('\n', SkillHintPoint.ContextBlock("pdf"));
    }

    [Fact]
    public async Task ConfidentNoFit_IsNullWithoutFallback_AndNoBlock()
    {
        var client = RecordingJevClient.Answering(Result("pdf", 0.9, 0.1));
        var (decisions, diagnostics) = Runner(client);

        var decision = await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput("rename a variable", Skills));

        Assert.Null(decision.Value);
        Assert.Equal(0.9, decision.Confidence!.Value, 10);
        Assert.False(decision.FallbackUsed);
        var log = diagnostics.Single();
        Assert.False(log.FallbackUsed);
        Assert.Null(log.Chosen);

        Assert.Null(await new JevSkillHinter(decisions).HintBlockAsync("rename a variable", Catalog(("pdf", "PDF.")), default));
    }

    [Theory]
    [InlineData(0.5, 0.9, 0.5)] // low choice confidence
    [InlineData(0.9, 0.5, 0.5)] // noul exactly 0.5 counts as a fit: min(0.9, 0.5)
    public async Task LowConfidence_FallsBack_LoggingTheConfidence(double choiceConfidence, double fits, double expected)
    {
        var client = RecordingJevClient.Answering(Result("pdf", choiceConfidence, fits));
        var (decisions, diagnostics) = Runner(client, threshold: 0.7);

        var decision = await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput("merge PDFs", Skills));

        Assert.Null(decision.Value);
        Assert.True(decision.FallbackUsed);
        Assert.Equal(JevFallbackReasons.LowConfidence, decision.FallbackReason);
        var log = diagnostics.Single();
        Assert.Equal(JevFallbackReasons.LowConfidence, log.FallbackReason);
        Assert.Equal(expected, log.Confidence);
        Assert.Null(log.Chosen);
        Assert.Null(await new JevSkillHinter(decisions).HintBlockAsync("merge PDFs", Catalog(("pdf", "PDF.")), default));
    }

    [Fact]
    public async Task DefaultThreshold_Is07()
    {
        var (decisions, _) = Runner(RecordingJevClient.Answering(Result("pdf", 0.69, 0.9)));
        Assert.Equal(0.7, decisions.ThresholdFor(new SkillHintPoint()));
        var decision = await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput("merge PDFs", Skills));
        Assert.Equal(JevFallbackReasons.LowConfidence, decision.FallbackReason);
    }

    public static TheoryData<string, JevResult> Uninterpretable => new()
    {
        { "unknown choice", Result("nope", 0.9, 0.9) },
        { "null choice", Result(null, 0.9, 0.9) },
        { "missing skill answer", Result("pdf", 0.9, 0.9, includeSkill: false) },
        { "missing fits answer", Result("pdf", 0.9, 0.9, includeFits: false) },
        { "null choice confidence", Result("pdf", null, 0.9) },
        { "NaN choice confidence", Result("pdf", double.NaN, 0.9) },
        { "null noul", Result("pdf", 0.9, null) },
        { "NaN noul", Result("pdf", 0.9, double.NaN) }
    };

    [Theory]
    [MemberData(nameof(Uninterpretable))]
    public async Task Uninterpretable_FallsBackWithNoInterpretation(string scenario, JevResult result)
    {
        _ = scenario;
        var (decisions, diagnostics) = Runner(RecordingJevClient.Answering(result));

        var decision = await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput("merge PDFs", Skills));

        Assert.Null(decision.Value);
        Assert.True(decision.FallbackUsed);
        var log = diagnostics.Single();
        Assert.Equal(JevFallbackReasons.NoInterpretation, log.FallbackReason);
        Assert.Null(log.Chosen);
    }

    [Fact]
    public async Task NoKey_LogsOneNoKeyEvent_AndNoBlock()
    {
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        var diagnostics = new CapturingJevDiagnostics();
        var decisions = JevDecisions.Create(new Settings(Jev: new JevSettings(ApiKey: "${" + unset + "}", Enabled: true)), diagnostics);

        Assert.Null(await new JevSkillHinter(decisions).HintBlockAsync("merge PDFs", Catalog(("pdf", "PDF.")), default));

        var log = diagnostics.Single();
        Assert.Equal("skill.hint", log.Point);
        Assert.True(log.FallbackUsed);
        Assert.Equal(JevFallbackReasons.NoKey, log.FallbackReason);
    }

    public static TheoryData<Exception, string> Failures => new()
    {
        { new OperationCanceledException(), JevFallbackReasons.Timeout },
        { new JevException("boom", 529), JevFallbackReasons.HttpError },
        { new HttpRequestException("down"), JevFallbackReasons.HttpError },
        { new JevException("bad body"), JevFallbackReasons.InvalidResponse }
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Failure_IsSwallowed_AndYieldsNoBlock(Exception failure, string reason)
    {
        var client = RecordingJevClient.Throwing(failure);
        var (decisions, diagnostics) = Runner(client);

        Assert.Null(await new JevSkillHinter(decisions).HintBlockAsync("merge PDFs", Catalog(("pdf", "PDF.")), default));

        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.True(log.FallbackUsed);
        Assert.Equal(reason, log.FallbackReason);
    }

    [Fact]
    public async Task EmptyCatalog_MakesNoRequest_AndLogsNothing()
    {
        var client = RecordingJevClient.Answering(Result("pdf", 0.9, 0.9));
        var (decisions, diagnostics) = Runner(client);

        Assert.Null(await new JevSkillHinter(decisions).HintBlockAsync("merge PDFs", SkillCatalog.Empty, default));

        Assert.Empty(client.Requests);
        Assert.Empty(diagnostics.Events);
    }

    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        var (decisions, _) = Runner(RecordingJevClient.Answering(Result("pdf", 0.9, 0.9)));
        var hinter = new JevSkillHinter(decisions);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hinter.HintBlockAsync("merge PDFs", Catalog(("pdf", "PDF.")), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hinter.HintBlockAsync("merge PDFs", SkillCatalog.Empty, cts.Token));

        using var midCall = new CancellationTokenSource();
        var cancelling = new RecordingJevClient((_, _, token) =>
        {
            midCall.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Result("pdf", 0.9, 0.9));
        });
        var (midDecisions, _) = Runner(cancelling);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new JevSkillHinter(midDecisions).HintBlockAsync("merge PDFs", Catalog(("pdf", "PDF.")), midCall.Token));
    }

    [Fact]
    public async Task Request_HasChoiceAndNoul_WithCandidateOptions_CriteriaAndOrderedState()
    {
        var client = RecordingJevClient.Answering(Result("pdf", 0.9, 0.9));
        var (decisions, _) = Runner(client);

        await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput("  merge\n\tthese   PDFs  ", Skills));

        var (state, questions) = Assert.Single(client.Requests);
        Assert.Equal(["skill", "fits"], questions.Select(q => q.Id));
        Assert.Equal(["choice", "noul"], questions.Select(q => q.Type));

        var choice = Assert.IsType<ChoiceQuestion>(questions[0]);
        Assert.Equal(["docx", "pdf"], choice.Options.Keys);
        Assert.Equal(["skill docx", "skill pdf"], choice.Options.Values);
        Assert.Equal(
            "The state holds a developer's request to a coding agent (\"request\") and the agent's available skills (\"skills\"), " +
            "each with a \"name\" and a \"description\". Pick the skill that best fits the request.", choice.Instructions);

        var fits = Assert.IsType<NoulQuestion>(questions[1]);
        Assert.Equal(
            "The state holds a developer's request to a coding agent (\"request\") and the agent's available skills (\"skills\"), " +
            "each with a \"name\" and a \"description\". Does one of the listed skills clearly fit the request, so the agent should use it?",
            fits.Instructions);
        Assert.Equal("A listed skill is clearly meant for this kind of request.", fits.TrueCriteria);
        Assert.Equal("No listed skill is clearly meant for this request.", fits.FalseCriteria);

        Assert.Equal(
            "{\"request\":\"merge these PDFs\",\"skills\":[" +
            "{\"name\":\"docx\",\"description\":\"Create and edit Word documents.\"}," +
            "{\"name\":\"pdf\",\"description\":\"Merge, split and fill PDF files.\"}]}", state);
    }

    [Fact]
    public void BuildRequest_IsDeterministic()
    {
        var input = new SkillHintInput("merge PDFs ✓ 🥷", Skills);
        var first = new SkillHintPoint().BuildRequest(input);
        var second = new SkillHintPoint().BuildRequest(input);

        Assert.Equal(first.State, second.State);
        Assert.Equal(first.Questions.Select(JevLimits.QuestionBytes), second.Questions.Select(JevLimits.QuestionBytes));
        Assert.Equal(first.Questions, second.Questions, (a, b) => a.Id == b.Id && a.Type == b.Type && a.Instructions == b.Instructions);
    }

    [Fact]
    public async Task HugePromptAndCatalog_FitOneRequest_WithParseableState()
    {
        var client = RecordingJevClient.Answering(Result("s-000", 0.9, 0.9));
        var (decisions, diagnostics) = Runner(client);
        string prompt = string.Concat(Enumerable.Repeat("ž🥷 merge ", 200_000 / 13 + 1));
        var skills = ManySkills(255, i => $"s-{i:D3}", 1024);

        var decision = await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput(prompt, skills));

        Assert.Equal("s-000", decision.Value);
        var (state, questions) = Assert.Single(client.Requests);
        Assert.True(Encoding.UTF8.GetByteCount(state) + questions.Max(JevLimits.QuestionBytes) <= JevLimits.MaxStateAndQuestionBytes);
        using var doc = JsonDocument.Parse(state);
        string request = doc.RootElement.GetProperty("request").GetString()!;
        Assert.EndsWith("…", request);
        Assert.True(Encoding.UTF8.GetByteCount(request) <= SkillHintPoint.MaxPromptBytes);
        Assert.False(request.Length > 0 && char.IsHighSurrogate(request[^2]));
        Assert.Equal(255, doc.RootElement.GetProperty("skills").GetArrayLength());
        Assert.False(diagnostics.Single().FallbackUsed);
    }

    [Fact]
    public async Task HugePromptAndLongNamedCatalog_CutsPromptFurther_SoStateStaysParseable()
    {
        var client = RecordingJevClient.Answering(Result("pdf", 0.9, 0.9));
        var (decisions, _) = Runner(client);
        string prompt = string.Concat(Enumerable.Repeat("merge the files ", 200_000 / 16 + 1));
        // 20-char names: at description cap 0 the state with an 8,000-byte prompt is still over budget.
        var skills = ManySkills(255, i => $"skill-{i:D3}-" + new string('x', 10), 1024);
        Assert.All(skills, s => Assert.Equal(20, s.Name.Length));

        await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput(prompt, skills));

        var (state, questions) = Assert.Single(client.Requests);
        Assert.True(Encoding.UTF8.GetByteCount(state) + questions.Max(JevLimits.QuestionBytes) <= JevLimits.MaxStateAndQuestionBytes);
        using var doc = JsonDocument.Parse(state);
        Assert.Equal(255, doc.RootElement.GetProperty("skills").GetArrayLength());
        string request = doc.RootElement.GetProperty("request").GetString()!;
        Assert.EndsWith("…", request);
        Assert.True(Encoding.UTF8.GetByteCount(request) < SkillHintPoint.MaxPromptBytes);
    }

    [Fact]
    public void DescriptionCut_NeverSplitsASurrogatePair()
    {
        var skills = new List<SkillMetadata> { new("pdf", new string('d', 1023) + "🥷" + "tail", "/skills/pdf/SKILL.md") };

        var request = new SkillHintPoint().BuildRequest(new SkillHintInput("merge", skills));

        using var doc = JsonDocument.Parse(request.State);
        string description = doc.RootElement.GetProperty("skills")[0].GetProperty("description").GetString()!;
        Assert.EndsWith("…", description);
        for (int i = 0; i < description.Length; i++)
        {
            Assert.False(char.IsHighSurrogate(description[i]) && (i + 1 >= description.Length || !char.IsLowSurrogate(description[i + 1])));
            Assert.False(char.IsLowSurrogate(description[i]) && (i == 0 || !char.IsHighSurrogate(description[i - 1])));
        }
    }

    [Fact]
    public void DescriptionCut_TrimsBeforeTheEllipsis()
    {
        var skills = new List<SkillMetadata> { new("pdf", new string('d', 1023) + " tail", "/skills/pdf/SKILL.md") };

        var request = new SkillHintPoint().BuildRequest(new SkillHintInput("merge", skills));

        using var doc = JsonDocument.Parse(request.State);
        Assert.Equal(new string('d', 1023) + "…", doc.RootElement.GetProperty("skills")[0].GetProperty("description").GetString());
    }

    [Fact]
    public async Task QuestionAloneOverflowing_FallsBackWithInvalidRequest_WithoutCalling()
    {
        var client = RecordingJevClient.Answering(Result("pdf", 0.9, 0.9));
        var (decisions, diagnostics) = Runner(client);
        // 255 options with 64-char names: the choice question alone is over the byte budget.
        var skills = ManySkills(255, i => $"s-{i:D3}-" + new string('x', 58), 10);

        var decision = await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput("merge", skills));

        Assert.Null(decision.Value);
        Assert.Empty(client.Requests);
        Assert.Equal(JevFallbackReasons.InvalidRequest, diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task MoreThan255Skills_UsesFirst255InCatalogOrder()
    {
        var client = RecordingJevClient.Answering(Result("s-299", 0.9, 0.9));
        var (decisions, diagnostics) = Runner(client);
        var skills = ManySkills(300, i => $"s-{i:D3}", 8);

        var decision = await decisions.RunAsync(new SkillHintPoint(), new SkillHintInput("merge", skills));

        var (state, questions) = Assert.Single(client.Requests);
        var expected = skills.Take(255).Select(s => s.Name).ToList();
        Assert.Equal(expected, Assert.IsType<ChoiceQuestion>(questions[0]).Options.Keys);
        using var doc = JsonDocument.Parse(state);
        Assert.Equal(expected, doc.RootElement.GetProperty("skills").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        // A choice outside the candidates is never named.
        Assert.Null(decision.Value);
        Assert.Equal(JevFallbackReasons.NoInterpretation, diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task MultilineDescriptions_AreCollapsedInState()
    {
        var client = RecordingJevClient.Answering(Result("pdf", 0.9, 0.9));
        var (decisions, _) = Runner(client);
        var catalog = Catalog(("pdf", "|\n  Merge and split\n\n  PDF   files.\n"));
        Assert.Contains('\n', Assert.Single(catalog.Entries).Description);

        await new JevSkillHinter(decisions).HintBlockAsync("merge", catalog, default);

        using var doc = JsonDocument.Parse(Assert.Single(client.Requests).State);
        Assert.Equal("Merge and split PDF files.",
            doc.RootElement.GetProperty("skills")[0].GetProperty("description").GetString());
    }
}
