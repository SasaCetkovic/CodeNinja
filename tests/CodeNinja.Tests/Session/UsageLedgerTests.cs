using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

public sealed class UsageLedgerTests : IDisposable
{
    private static readonly Profile Priced = new("api", Model: "m", Provider: "gateway", Cost: "premium",
        Pricing: new ApiPricing(3, 2m, 10m, 0.5m));
    private static readonly ProviderCallRecord Call = new("m", "ok", "stop", 1000, 800, 100, 99);
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-usage-").FullName;
    private string Transcript => Path.Combine(_folder, "root.jsonl");
    private string Sidecar => Path.ChangeExtension(Transcript, ".usage");
    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void RateIsPerCall_ReadsAndWritesAreNotFresh_ReasoningIsNotExtraOutput()
    {
        var ledger = new UsageLedger("root");
        var first = ledger.Record(Priced, Call);
        Assert.Equal(0.0018m, first.CostUsd);
        Assert.Equal(3, first.RateVersion);
        var writes = Priced with { Pricing = Priced.Pricing! with { CacheWrite = 3m, Version = 4 } };
        var second = ledger.Record(writes, Call with { CacheWriteTokens = 100 });
        Assert.Equal(0.0019m, second.CostUsd);
        Assert.Equal(4, second.RateVersion);
        Assert.Equal(0.0037m, ledger.Report().Total.CompleteCostUsd);
        var explicitCost = ledger.Record(writes, Call with { ReportedCostUsd = 0.0000183m, InputTokens = null });
        Assert.Equal(0.0000183m, explicitCost.CostUsd);
        Assert.Null(explicitCost.RateVersion);
        Assert.Equal(0.0037183m, ledger.Report().Total.CompleteCostUsd);
    }

    [Fact]
    public void UnknownOrSubscriptionIsNeverFree_ImpossibleAndMissingCountersCannotBePriced()
    {
        var ledger = new UsageLedger("root");
        Assert.Null(ledger.Record(Priced with { Pricing = null }, Call).CostUsd);
        Assert.Null(ledger.Record(Priced, Call with { Model = "different" }).CostUsd);
        Assert.Null(ledger.Record(Priced with { Cost = "subscription" }, Call).CostUsd);
        Assert.Null(ledger.Record(Priced with { Auth = "chatgpt" }, Call with { ReportedCostUsd = 0 }).CostUsd);
        Assert.Null(ledger.Record(Priced, Call with { InputTokens = null }).CostUsd);
        Assert.Null(ledger.Record(Priced, Call with { CachedInputTokens = null }).CostUsd);
        Assert.Null(ledger.Record(Priced, Call with { CacheWriteTokens = 201 }).CostUsd);
        Assert.Null(ledger.Record(Priced, Call with { OutputTokens = -1 }).CostUsd);
        Assert.Null(ledger.Record(Priced with { Pricing = Priced.Pricing! with { CacheWrite = 3 } }, Call).CostUsd);
        Assert.Null(ledger.Report().Total.CompleteCostUsd);
        Assert.Equal(0, ledger.Report().Total.Cost.Known);
        ledger.Record(Priced, Call with { ReportedCostUsd = 0 });
        Assert.Equal(1, ledger.Report().Total.Cost.Known);
        Assert.Null(ledger.Report().Total.CompleteCostUsd);
    }

    [Fact]
    public void CacheShareUsesPairedTotals_AndAuxiliaryCallsCannotReplaceAnAgentsLastInput()
    {
        var ledger = new UsageLedger("root");
        ledger.Record(Priced, Call with { InputTokens = null });
        ledger.Record(Priced, Call with { InputTokens = 0, CachedInputTokens = 0 });
        ledger.Record(Priced, Call with { CachedInputTokens = null });
        ledger.Record(Priced, Call with { InputTokens = 3 });
        Assert.Null(ledger.Report().Total.CachePercent);
        ledger.Record(Priced, Call);
        ledger.Record(Priced, Call with { InputTokens = 9000, CachedInputTokens = 0 }, agentId: "root.1");
        ledger.Record(Priced, Call with { InputTokens = 11, CachedInputTokens = null }, "questionFork", "root.1");
        ledger.Record(Priced, Call with { InputTokens = 12, CachedInputTokens = null }, "goal");
        var report = ledger.Report();
        Assert.Equal(2, report.Total.CacheSamples);
        Assert.Equal(8m, report.Total.CachePercent);
        Assert.Equal(80m, report.Main.CachePercent);
        Assert.Equal(0m, report.Children.CachePercent);
        Assert.Equal(1000, ledger.ForAgent("root").LastInputTokens);
        Assert.Equal(9000, ledger.ForAgent("root.1").LastInputTokens);
        Assert.Null(ledger.ForAgent("root.2").LastInputTokens);
    }

    [Fact]
    public async Task ParallelRequestsPersistOncePerCall_NotOncePerAgent_ResumeDeduplicatesByRequest()
    {
        var ledger = new UsageLedger("root", Transcript);
        var profile = Priced with { ApiKey = "private-api-key", Endpoint = "private-endpoint" };
        ledger.Record(profile, Call with { Error = "private-body", Outcome = "error" });
        await Task.WhenAll(Enumerable.Range(1, 8).Select(n => Task.Run(() =>
        {
            for (var i = 0; i < 10; i++)
                ledger.Record(profile, Call, agentId: $"root.{n}");
        })));

        var lines = File.ReadAllLines(Sidecar);
        Assert.Equal(81, lines.Length);
        Assert.DoesNotContain("private-", File.ReadAllText(Sidecar));
        Assert.False(File.Exists(Transcript));
        Assert.Equal(80, ledger.Report().Children.Calls);
        Assert.Equal(81 * 0.0018m, ledger.Report().Total.CompleteCostUsd);
        File.AppendAllText(Sidecar, lines[0] + "\n");
        var restored = new UsageLedger("root", Transcript, resume: true);
        Assert.Equal(ledger.Report(), restored.Report());
        Assert.Equal(10, restored.ForAgent("root.3").Calls);
        restored.Record(profile, Call);
        Assert.Equal(82, new UsageLedger("root", Transcript, resume: true).Report().Total.Calls);
    }

    [Fact]
    public void LegacyOrDamagedHistoryRetainsAnIncompleteMarkerAndDoesNotLoseLaterCalls()
    {
        var legacy = new UsageLedger("root", Transcript, resume: true);
        Assert.True(legacy.Report().Total.MissingHistory);
        legacy.Record(Priced, Call);
        var restored = new UsageLedger("root", Transcript, resume: true);
        Assert.True(restored.Report().Total.MissingHistory);
        Assert.Null(restored.ForAgent("root").CompleteCostUsd);
        File.AppendAllText(Sidecar, "{\"requestId\":");
        var interrupted = new UsageLedger("root", Transcript, resume: true);
        interrupted.Record(Priced, Call);
        Assert.Equal(2, new UsageLedger("root", Transcript, resume: true).Report().Total.Calls);
        var fork = new UsageLedger("fork", Path.Combine(_folder, "fork.jsonl"));
        Assert.Equal(0, fork.Report().Total.Calls);
        Assert.False(fork.Report().Total.MissingHistory);
    }

    [Fact]
    public void NewLedgersArePrivateAndResumingDoesNotReadOrAppendThroughASymlink()
    {
        if (OperatingSystem.IsWindows()) return;
        new UsageLedger("root", Transcript).Record(Priced, Call);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Sidecar));
        var moved = Sidecar + ".moved";
        File.Move(Sidecar, moved);
        File.CreateSymbolicLink(Sidecar, moved);
        var linked = new UsageLedger("root", Transcript, resume: true);
        Assert.True(linked.Report().Total.MissingHistory);
        Assert.Equal(0, linked.Report().Total.Calls);
        linked.Record(Priced, Call);
        Assert.True(linked.Report().WriteFailed);
        Assert.Single(File.ReadLines(moved));
    }

    [Fact]
    public void FailedWritesDoNotDisruptLiveTotals()
    {
        Directory.CreateDirectory(Sidecar);
        var ledger = new UsageLedger("root", Transcript);
        ledger.Record(Priced, Call);
        Assert.True(ledger.Report().WriteFailed);
        Assert.Equal(0.0018m, ledger.Report().Total.CompleteCostUsd);
    }
}
