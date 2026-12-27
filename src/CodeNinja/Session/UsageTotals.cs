using CodeNinja.Providers;

namespace CodeNinja.Session;

// A value and its coverage must travel together. In particular a known $0 is different from no reported cost.
internal readonly record struct UsageSum(decimal Value, int Known)
{
    public UsageSum Add(decimal? amount) => amount is >= 0 && amount <= decimal.MaxValue - Value
        ? new UsageSum(Value + amount.Value, Known + 1)
        : this;
}

internal sealed record UsageReport(UsageSnapshot Main, UsageSnapshot Children, UsageSnapshot Total, bool WriteFailed);

internal sealed record UsageSnapshot(
    int Calls,
    int ExternalRuns,
    UsageSum Input,
    UsageSum CacheReads,
    UsageSum CacheWrites,
    UsageSum Output,
    UsageSum Cost,
    long? LastInputTokens,
    decimal? CachePercent,
    int CacheSamples,
    bool MissingHistory)
{
    public decimal? CompleteCostUsd => !MissingHistory && Calls > 0 && Calls == Cost.Known ? Cost.Value : null;
}

internal sealed class UsageTotals
{
    private int _calls;
    private int _externalRuns;
    private UsageSum _input;
    private UsageSum _reads;
    private UsageSum _writes;
    private UsageSum _output;
    private UsageSum _cost;
    private long? _lastInput;
    private decimal _eligibleInput;
    private decimal _eligibleReads;
    private int _samples;

    public void Add(UsageRecord record)
    {
        _calls++;
        if (record.Purpose == "external")
        {
            _externalRuns++;
        }

        _input = _input.Add(record.InputTokens);
        _reads = _reads.Add(record.CachedInputTokens);
        _writes = _writes.Add(record.CacheWriteTokens);
        _output = _output.Add(record.OutputTokens);
        _cost = _cost.Add(record.CostUsd);
        if (record.Outcome == ProviderDiagnosticsChatClient.Ok && record.Purpose is "turn" or "repair")
        {
            _lastInput = record.InputTokens;
        }

        // Only paired measurements contribute. Never average per-request cache percentages.
        if (record.InputTokens is > 0 and { } input && record.CachedInputTokens is >= 0 and { } cached &&
            cached <= input && (record.CacheWriteTokens ?? 0) <= input - cached)
        {
            _eligibleInput += input;
            _eligibleReads += cached;
            _samples++;
        }
    }

    public UsageSnapshot Snapshot(bool missingHistory) => new(
        _calls, _externalRuns, _input, _reads, _writes, _output, _cost, _lastInput,
        _eligibleInput > 0 ? _eligibleReads * 100m / _eligibleInput : null, _samples, missingHistory);
}
