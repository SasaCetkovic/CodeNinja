using CodeNinja.Cli;
using CodeNinja.Providers;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR26: the context fill, the meter's compact token format and line, the warning text and latch, and the root-only
/// prompt-token tracker.
/// </summary>
public sealed class ContextMeterTests
{
    [Theory]
    [InlineData(0, "0")]
    [InlineData(850, "850")]
    [InlineData(999, "999")]
    [InlineData(1000, "1k")]
    [InlineData(1234, "1.2k")]
    [InlineData(1250, "1.3k")]
    [InlineData(9949, "9.9k")]
    [InlineData(9950, "10k")]
    [InlineData(10_499, "10k")]
    [InlineData(10_500, "11k")]
    [InlineData(54_321, "54k")]
    [InlineData(128_000, "128k")]
    [InlineData(262_144, "262k")]
    [InlineData(999_499, "999k")]
    [InlineData(999_500, "1M")]
    [InlineData(999_999, "1M")]
    [InlineData(1_000_000, "1M")]
    [InlineData(1_048_576, "1M")]
    [InlineData(1_500_000, "1.5M")]
    [InlineData(12_345_678, "12M")]
    public void FormatCompact_FollowsTheUnitRules(long tokens, string expected)
    {
        Assert.Equal(expected, ContextMeter.FormatCompact(tokens));
    }

    [Theory]
    [InlineData(54_321, 128_000, 42)]
    [InlineData(127_999, 128_000, 99)]
    [InlineData(128_000, 128_000, 100)]
    [InlineData(140_000, 128_000, 109)]
    [InlineData(0, 128_000, 0)]
    [InlineData(1_279, 128_000, 0)]
    [InlineData(1_280, 128_000, 1)]
    public void Percent_IsFloored_AndMayExceed100(long tokens, int window, long expected)
    {
        Assert.Equal(expected, new ContextFill(tokens, Estimated: false, window).Percent);
    }

    [Fact]
    public void Percent_IsNullWithoutAWindow()
    {
        Assert.Null(new ContextFill(54_321, Estimated: false, Window: null).Percent);
    }

    [Fact]
    public void Of_PrefersReportedTokens_AndEstimatesOnlyWithoutThem()
    {
        int estimates = 0;
        var reported = ContextFill.Of(54_321, 128_000, () => { estimates++; return 7; });
        Assert.Equal(new ContextFill(54_321, Estimated: false, 128_000), reported);
        Assert.Equal(0, estimates);

        var estimated = ContextFill.Of(null, 128_000, () => { estimates++; return 7; });
        Assert.Equal(new ContextFill(7, Estimated: true, 128_000), estimated);
        Assert.Equal(1, estimates);
    }

    [Fact]
    public void MeterLine_ProviderFillWithAWindow()
    {
        Assert.Equal("context 42% · 54k / 128k", ContextMeter.MeterLine(new ContextFill(54_321, false, 128_000)));
    }

    [Fact]
    public void MeterLine_EstimatedFillMarksPercentAndCount()
    {
        Assert.Equal("context ~42% · ~54k / 128k (estimate)", ContextMeter.MeterLine(new ContextFill(54_321, true, 128_000)));
    }

    [Fact]
    public void MeterLine_Over100Percent()
    {
        Assert.Equal("context 109% · 140k / 128k", ContextMeter.MeterLine(new ContextFill(140_000, false, 128_000)));
    }

    [Fact]
    public void MeterLine_WithoutAWindowHasNoPercent()
    {
        Assert.Equal("context 54k", ContextMeter.MeterLine(new ContextFill(54_321, false, null)));
        Assert.Equal("context ~54k (estimate)", ContextMeter.MeterLine(new ContextFill(54_321, true, null)));
    }

    [Fact]
    public void MeterLine_UsesTheCompactWindow()
    {
        Assert.Equal("context 5% · 54k / 1M", ContextMeter.MeterLine(new ContextFill(54_321, false, 1_048_576)));
        Assert.Equal("context 0% · 850 / 262k", ContextMeter.MeterLine(new ContextFill(850, false, 262_144)));
    }

    [Fact]
    public void WarningLine_NamesThePercentAndTheSetting()
    {
        Assert.Equal("warning: the context is 62% full (context.warnPercent is 60); type /handoff to continue in a fresh session", ContextMeter.WarningLine(62, 60));
        Assert.Equal("warning: the context is 81% full (context.handoffPercent is 80); type /handoff to continue in a fresh session",
            ContextMeter.WarningLine(81, 80, "context.handoffPercent"));
    }

    [Fact]
    public void Latch_WarnsOncePerCrossing()
    {
        var latch = new ContextWarningLatch();
        var warned = new[] { 50, 62, 70, 55, 61 }.Select(percent => latch.ShouldWarn(percent, 60)).ToArray();
        Assert.Equal([false, true, false, false, true], warned);
        Assert.False(latch.IsArmed);
    }

    [Fact]
    public void Latch_StartsArmed_WarnsAtTheThreshold_AndRearmsOnRequest()
    {
        var latch = new ContextWarningLatch();
        Assert.True(latch.IsArmed);
        Assert.True(latch.ShouldWarn(60, 60));
        Assert.False(latch.ShouldWarn(90, 60));
        latch.Rearm();
        Assert.True(latch.ShouldWarn(90, 60));
    }

    [Fact]
    public void Latch_TakesAnyThreshold()
    {
        var latch = new ContextWarningLatch();
        Assert.False(latch.ShouldWarn(79, 80));
        Assert.True(latch.ShouldWarn(80, 80));
        Assert.False(latch.ShouldWarn(85, 80));
        Assert.False(latch.ShouldWarn(10, 80));
        Assert.True(latch.ShouldWarn(100, 80));
    }

    private static ProviderCallRecord Call(long? input) => new("m", ProviderDiagnosticsChatClient.Ok, "stop", input, null, 1, null);

    [Fact]
    public void Tracker_KeepsTheLastReportedValue_AndResets()
    {
        var tracker = new PromptTokenTracker();
        Assert.Null(tracker.Last);
        tracker.Record(Call(1000));
        tracker.Record(Call(null));
        Assert.Equal(1000, tracker.Last);
        tracker.Record(Call(2000));
        Assert.Equal(2000, tracker.Last);
        tracker.Reset();
        Assert.Null(tracker.Last);
    }

    [Fact]
    public void Tracker_First_IsUnsetInitially()
    {
        Assert.Null(new PromptTokenTracker().First);
    }

    [Fact]
    public void Tracker_First_IgnoresRecordsWithoutTokens()
    {
        var tracker = new PromptTokenTracker();
        tracker.Record(Call(null));
        Assert.Null(tracker.First);
        tracker.Record(Call(300));
        tracker.Record(Call(null));
        Assert.Equal(300, tracker.First);
    }

    [Fact]
    public void Tracker_First_IsKeptAcrossLaterRecords()
    {
        var tracker = new PromptTokenTracker();
        tracker.Record(Call(300));
        tracker.Record(Call(350));
        tracker.Record(Call(200));
        Assert.Equal(300, tracker.First);
        Assert.Equal(200, tracker.Last);
    }

    [Fact]
    public void Tracker_First_IsClearedByReset_AndSetAgainByTheNextRecord()
    {
        var tracker = new PromptTokenTracker();
        tracker.Record(Call(300));
        tracker.Reset();
        Assert.Null(tracker.First);
        tracker.Record(Call(900));
        tracker.Record(Call(950));
        Assert.Equal(900, tracker.First);
    }

    [Fact]
    public async Task Tracker_IsThreadSafe()
    {
        var tracker = new PromptTokenTracker();
        await Task.WhenAll(Enumerable.Range(1, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 1000; i++)
            {
                tracker.Record(Call(worker));
                _ = tracker.Last;
            }
        })));
        Assert.InRange(tracker.Last!.Value, 1, 8);
    }
}
