using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Session;

public sealed class UsageResumeTests : IDisposable
{
    private static readonly Profile Profile = new("api", Model: "m", Provider: "gateway");
    private static readonly ProviderCallRecord Call = new("m", "ok", "stop", 100, 25, 10, 5, ReportedCostUsd: 1);
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-usage-resume-").FullName;
    private string Transcript => Path.Combine(_folder, "root.jsonl");
    private string Sidecar => Path.ChangeExtension(Transcript, ".usage");
    private UsageLedger Resume() => new("root", Transcript, resume: true);
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private SessionHeader Header() => new(Guid.CreateVersion7().ToString(), ProjectTrust.Canonical(_folder), Profile.Name,
        PrefixHashes.Compute([], new PrefixParts("variant", "instructions")));

    [Theory]
    [InlineData("acp")]
    [InlineData("handoff")]
    [InlineData("fork")]
    [InlineData("recovery")]
    public void ResumingBeforeTheFirstLocalPromptDoesNotInventMissingCharges(string kind)
    {
        var header = Header();
        var id = header.SessionId;
        using (var store = SessionStore.Create(_folder, id, () => header))
        {
            store.Initialize();
            if (kind == "handoff")
            {
                store.AppendHandoffEvent(Guid.CreateVersion7().ToString(), id, "handoff.md");
                store.AppendGoalEvent("carried", null);
            }
            else if (kind is "fork" or "recovery")
            {
                store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "inherited")));
                store.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, "reply")));
                if (kind == "fork")
                {
                    var copy = store.PublishBranch(store.ReadTurns().Cut(1), Header(), null, AgentMode.Ask, _ => false, default);
                    id = copy.Store.SessionId;
                    copy.Store.Dispose();
                }
            }
        }

        if (kind == "recovery")
        {
            var source = SessionStore.PathFor(_folder, id);
            File.AppendAllText(source, "{\"t\":");
            using var stream = SessionStore.OpenExclusive(source, FileAccess.Read);
            id = SessionStore.PublishRecovery(_folder, header.Cwd, SessionStore.PreviewRecovery(stream, default), default);
        }

        var path = SessionStore.PathFor(_folder, id);
        var opened = kind == "acp" ? SessionStore.OpenIntactRoot(_folder, id, header.Cwd, default) : SessionStore.Open(path);
        using (opened.Store)
        {
            var session = new CodeNinja.Session.Session(_folder, Profile, store: opened.Store);
            session.Restore(opened.Session.Units);
            Assert.Equal(0, session.Usage.Report().Total.Calls);
            Assert.False(session.Usage.Report().Total.MissingHistory);
            Assert.False(File.Exists(Path.ChangeExtension(path, ".usage")));
            session.CommitUserMessage(new ChatMessage(ChatRole.User, "new work"));
            session.Usage.Record(Profile, Call);
        }

        using (var resumed = SessionStore.Open(path).Store)
        {
            var ledger = new CodeNinja.Session.Session(_folder, Profile, store: resumed).Usage;
            Assert.Equal(1, ledger.Report().Total.CompleteCostUsd);
        }

        File.Delete(Path.ChangeExtension(path, ".usage"));
        using var legacy = SessionStore.Open(path).Store;
        Assert.True(new CodeNinja.Session.Session(_folder, Profile, store: legacy).Usage.Report().Total.MissingHistory);
    }

    [Fact]
    public void EmptyTranscriptStillLoadsAuxiliaryUsageAndDetectsDamage()
    {
        var header = Header();
        using (var store = SessionStore.Create(_folder, header.SessionId, () => header))
        {
            store.Initialize();
            new CodeNinja.Session.Session(_folder, Profile, store: store).Usage.Record(Profile, Call, "chatFork");
        }

        var path = SessionStore.PathFor(_folder, header.SessionId);
        File.AppendAllText(Path.ChangeExtension(path, ".usage"), "torn");
        using var resumed = SessionStore.Open(path).Store;
        var total = new CodeNinja.Session.Session(_folder, Profile, store: resumed).Usage.Report().Total;
        Assert.Equal(1, total.Calls);
        Assert.True(total.MissingHistory);
    }

    [Fact]
    public void NewChildMeterDoesNotInheritRootGapsButAggregateAndHistoricalAgentsStayIncomplete()
    {
        new UsageLedger("root", Transcript).Record(Profile, Call, agentId: "root.1");
        File.AppendAllText(Sidecar, "torn");
        var ledger = Resume();
        ledger.Record(Profile, Call, agentId: "root.2");
        var child = ledger.ForAgent("root.2");
        Assert.False(child.MissingHistory);
        Assert.Equal(1, child.CompleteCostUsd);
        Assert.Contains("cache_read_pct=\"25\"", ModelMeterChatClient.Format(1, null, child));
        Assert.True(ledger.ForAgent("root.1").MissingHistory);
        Assert.True(ledger.Report().Main.MissingHistory);
        Assert.True(ledger.Report().Children.MissingHistory);
        Assert.True(ledger.Report().Total.MissingHistory);
    }

    [Fact]
    public void FailedAttemptsAreBillableButCannotSetOrEraseLastSuccessfulInput()
    {
        var ledger = new UsageLedger("root", Transcript);
        ledger.Record(Profile, Call);
        ledger.Record(Profile, Call with { Outcome = "error", InputTokens = 900 });
        Assert.Equal(100, ledger.Report().Main.LastInputTokens);
        ledger.Record(Profile, Call with { Repair = true, InputTokens = 200 });
        ledger.Record(Profile, Call with { Repair = true, Outcome = "error", InputTokens = null });
        ledger.Record(Profile, Call with { Outcome = "error" }, agentId: "root.1");
        var report = ledger.Report();
        Assert.Equal(5, report.Total.CompleteCostUsd);
        Assert.Equal(1300, report.Total.Input.Value);
        Assert.Equal(200, report.Main.LastInputTokens);
        Assert.Null(report.Children.LastInputTokens);
        Assert.Equal(report, Resume().Report());
        ledger.Record(Profile, Call with { InputTokens = null });
        Assert.Null(ledger.Report().Main.LastInputTokens);
    }

    [Fact]
    public void ACallCanPrecedeLazySessionDirectoryCreation()
    {
        var path = Path.Combine(_folder, "not-created", "root.jsonl");
        var ledger = new UsageLedger("root", path);
        ledger.Record(Profile, Call);
        Assert.False(ledger.Report().WriteFailed);
        Assert.False(File.Exists(path));
        Assert.Equal(ledger.Report(), new UsageLedger("root", path, resume: true).Report());
    }

    [Fact]
    public void FailureOnTheFinalAppendSurvivesResumeWithoutCorruptingTheLastGoodRecord()
    {
        var ledger = new UsageLedger("root", Transcript);
        ledger.Record(Profile, Call);
        using (File.Open(Sidecar, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            ledger.Record(Profile, Call);
            Assert.True(ledger.Report().WriteFailed);
            Assert.Equal(2, ledger.Report().Total.CompleteCostUsd);
        }

        var resumed = Resume();
        Assert.True(resumed.Report().Total.MissingHistory);
        Assert.Single(File.ReadLines(Sidecar));
        resumed.Record(Profile, Call);
        var after = Resume().Report().Total;
        Assert.Equal(2, after.Calls);
        Assert.True(after.MissingHistory);
        Assert.Null(after.CompleteCostUsd);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SubsequentAppendKeepsBothRecordsAfterAnUnobservedTornTail(bool readFailed)
    {
        var ledger = new UsageLedger("root", Transcript);
        ledger.Record(Profile, Call);
        File.AppendAllText(Sidecar, "{\"version\":");
        if (readFailed)
        {
            using var busy = File.Open(Sidecar, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            ledger = Resume();
        }

        ledger.Record(Profile, Call);
        Assert.Equal(!readFailed, ledger.Report().WriteFailed);
        var total = Resume().Report().Total;
        Assert.True(total.MissingHistory);
        Assert.Equal(2, total.Calls);
    }

    [Fact]
    public void DeletedSidecarCannotMakeLaterCallsLookLikeTheEntireSession()
    {
        var ledger = new UsageLedger("root", Transcript);
        ledger.Record(Profile, Call);
        File.Delete(Sidecar);
        ledger.Record(Profile, Call);
        Assert.True(ledger.Report().WriteFailed);
        Assert.Equal(2, ledger.Report().Total.CompleteCostUsd);
        var restored = Resume().Report().Total;
        Assert.Equal(1, restored.Calls);
        Assert.True(restored.MissingHistory);
    }

    [Fact]
    public void AuxiliaryAndExternalRecordsRoundTripEvenWithoutAFinalNewline()
    {
        var ledger = new UsageLedger("root", Transcript);
        ledger.Record(Profile, Call, "questionFork", "root.1");
        ledger.Record(Profile, Call, "handoff");
        ledger.Record(Profile, new ProviderCallRecord(null, "unknown", null, null, null, null, null), "external", "root.2");
        File.WriteAllText(Sidecar, File.ReadAllText(Sidecar).TrimEnd('\n'));
        var resumed = Resume();
        Assert.Equal(ledger.Report(), resumed.Report());
        resumed.Record(Profile, Call, "goal");
        Assert.False(resumed.Report().WriteFailed);
        Assert.Equal(resumed.Report(), Resume().Report());
    }

    [Fact]
    public void InvalidRowsDoNotCreateChargesOrConsumeAValidRequestId()
    {
        var valid = UsageRecord.FromCall("root", null, Profile, Call, "turn", false);
        var bad = valid with { CostUsd = 1000 };
        string Json(UsageRecord row) => JsonSerializer.Serialize(row, SessionJsonContext.Default.UsageRecord);
        string[] lines =
        [
            Json(bad with { Profile = " " }), Json(bad with { Purpose = "" }), Json(bad with { Outcome = "invalid" }),
            Json(bad with { AgentId = "root" }), Json(bad with { AgentId = "other.1" }), Json(bad with { AgentId = "root.-1" }),
            Json(bad with { ReasoningTokens = -1 }), Json(bad with { RateVersion = 0 }), Json(bad with { AgentId = "root.1", Purpose = "external" }),
            Json(bad).Replace("\"agentId\":null,", ""), Json(bad).Replace("\"missingHistory\":false", "\"missingHistory\":true,\"missingHistory\":false"),
            Json(valid), Json(valid)
        ];
        File.WriteAllLines(Sidecar, lines);
        var report = Resume().Report();
        Assert.True(report.Total.MissingHistory);
        Assert.Equal(1, report.Total.Calls);
        Assert.Equal(1, report.Main.Cost.Value);
        Assert.Equal(0, report.Children.Calls);
    }
}
