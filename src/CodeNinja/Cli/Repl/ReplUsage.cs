using System.Globalization;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    // Side requests replay the same prefix; only a completed tool round can contribute a new block.
    private IChatClient WithModelMeter(IChatClient inner) =>
        _settings.Context?.ModelMeter == true ? new ModelMeterChatClient(inner) : inner;

    private void RecordRootProviderCall(ProviderCallRecord record) => RecordRootUsage(record, "turn");

    private void RecordRootUsage(ProviderCallRecord record, string purpose)
    {
        var ledger = Session.Usage;
        SaveUsage(ledger, CurrentProfile, record, purpose, null, JsonLines);
        // A failed stream may still be billable, but it never delivered a complete response to the context meter.
        if (record.Outcome == ProviderDiagnosticsChatClient.Ok && record.InputTokens is not < 0)
        {
            _promptTokens.Record(record);
            RecordStatusTokens();
        }

        RefreshHerdrMetadata(ledger);
    }

    private void RecordUsage(
        UsageLedger ledger,
        Profile profile,
        ProviderCallRecord record,
        string purpose,
        string? agentId,
        JsonLinesOutput? jsonLines)
    {
        SaveUsage(ledger, profile, record, purpose, agentId, jsonLines);
        RefreshHerdrMetadata(ledger);
    }

    private static void SaveUsage(
        UsageLedger ledger,
        Profile profile,
        ProviderCallRecord record,
        string purpose,
        string? agentId,
        JsonLinesOutput? jsonLines)
    {
        var usage = ledger.Record(profile, record, purpose, agentId);
        jsonLines?.Usage(record, agentId, usage);
    }

    private void RecordExternalUsage(Session.Session child, string profile, string runner)
    {
        // A runner can make any number of requests. Mark an uncovered run, not a fictional provider event.
        child.Usage.Record(new Profile(profile, Provider: runner), new ProviderCallRecord(null, "unknown", null, null, null, null, null),
            "external", child.SessionId);
        RefreshHerdrMetadata(child.Usage);
    }

    private void UsageCommand(CommandInput input)
    {
        if (input.Words.Length > 1)
        {
            _terminal.WriteLine("Usage: /usage");
            return;
        }

        var report = Session.Usage.Report();
        var total = report.Total;
        if (total.Calls == 0)
        {
            _terminal.WriteLine("No usage recorded for this session.");
        }
        else
        {
            _terminal.WriteLine("Session usage    Calls     Input    Output    Cache read    Write     Hit   Est. API cost");
            _terminal.WriteLine(UsageRow("Main", report.Main));
            _terminal.WriteLine(UsageRow("Children", report.Children));
            _terminal.WriteLine(UsageRow("Total", total));

            if (total.CacheSamples < total.Calls || total.CacheWrites.Known < total.Calls || total.Output.Known < total.Calls ||
                total.Cost.Known < total.Calls || total.MissingHistory)
            {
                _terminal.WriteLine("Incomplete coverage: ? unknown, * known subtotal. Hit uses only paired input and cache reads.");
            }

            if (total.ExternalRuns > 0)
            {
                _terminal.WriteLine($"Includes {total.ExternalRuns} external run(s) without usage; each counts once, regardless of provider calls.");
            }

            if (total.Cost.Known < total.Calls)
            {
                _terminal.WriteLine($"Estimated API cost covers {total.Cost.Known} of {total.Calls} calls. Subscription bills are not estimated.");
            }
        }

        if (total.MissingHistory)
        {
            _terminal.WriteLine("Historical coverage incomplete: earlier usage is missing or unreadable.");
        }

        if (report.WriteFailed)
        {
            _terminal.WriteLine("Could not save all usage. Resuming may omit calls.");
        }
    }

    private static string UsageRow(string label, UsageSnapshot row)
    {
        string Metric(UsageSum sum, bool usd = false)
        {
            if (sum.Known == 0)
            {
                return row.Calls == 0 ? "-" : "?";
            }

            var value = usd ? "$" + sum.Value.ToString("0.00##########################", CultureInfo.InvariantCulture)
                : sum.Value.ToString(CultureInfo.InvariantCulture);
            return value + (sum.Known < row.Calls || row.MissingHistory ? "*" : "");
        }

        var hit = row.CachePercent is { } share
            ? share.ToString("0.#", CultureInfo.InvariantCulture) + "%" + (row.CacheSamples < row.Calls || row.MissingHistory ? "*" : "")
            : row.Calls == 0 ? "-" : "?";
        return FormattableString.Invariant($"{label,-16} {row.Calls,5} {Metric(row.Input),9} {Metric(row.Output),9} {Metric(row.CacheReads),13} {Metric(row.CacheWrites),8} {hit,7} {Metric(row.Cost, usd: true),15}");
    }
}
