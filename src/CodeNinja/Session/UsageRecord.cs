using System.Globalization;
using CodeNinja.Providers;

namespace CodeNinja.Session;

// Deliberately not a serialized Profile or ProviderCallRecord. Neither secrets nor arbitrary error bodies belong here.
internal sealed record UsageRecord(
    int Version,
    Guid RequestId,
    string SessionId,
    string? AgentId,
    string Profile,
    string? Provider,
    string? Model,
    string Purpose,
    string Outcome,
    long? InputTokens,
    long? CachedInputTokens,
    long? CacheWriteTokens,
    long? OutputTokens,
    long? ReasoningTokens,
    decimal? CostUsd,
    int? RateVersion,
    bool MissingHistory)
{
    public static UsageRecord FromCall(string sessionId, string? agentId, Profile profile, ProviderCallRecord call, string purpose, bool missingHistory)
    {
        var model = call.Model ?? profile.Model;
        var (cost, version) = Price(profile, model, call);
        return new UsageRecord(1, Guid.CreateVersion7(), sessionId, agentId, profile.Name, profile.Provider, model,
            call.Repair ? "repair" : purpose, call.Outcome,
            Count(call.InputTokens), Count(call.CachedInputTokens), Count(call.CacheWriteTokens),
            Count(call.OutputTokens), Count(call.ReasoningTokens), cost, version, missingHistory);
    }

    public bool IsValidFor(string sessionId)
    {
        if (Version != 1 || SessionId != sessionId || RequestId == Guid.Empty || string.IsNullOrWhiteSpace(Profile) ||
            InputTokens < 0 || CachedInputTokens < 0 || CacheWriteTokens < 0 || OutputTokens < 0 || ReasoningTokens < 0 || CostUsd < 0 ||
            RateVersion is not null && (RateVersion <= 0 || CostUsd == null || InputTokens == null || OutputTokens == null || Model == null))
        {
            return false;
        }

        // The root has a null agent id. Accept only the positive, canonical child suffix allocated by this root.
        if (AgentId != null)
        {
            if (!AgentId.StartsWith(sessionId + ".", StringComparison.Ordinal)) return false;
            var suffix = AgentId.AsSpan(sessionId.Length + 1);
            if (!long.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0 ||
                !suffix.SequenceEqual(number.ToString(CultureInfo.InvariantCulture))) return false;
        }

        if (Purpose == "external")
        {
            return Outcome == "unknown" && AgentId != null && InputTokens == null && CachedInputTokens == null &&
                   CacheWriteTokens == null && OutputTokens == null && ReasoningTokens == null && CostUsd == null;
        }

        return Outcome is ProviderDiagnosticsChatClient.Ok or ProviderDiagnosticsChatClient.Error && Purpose switch
        {
            "turn" or "repair" => true,
            "questionFork" => AgentId != null,
            "goal" or "handoff" or "chatFork" => AgentId == null,
            _ => false
        };
    }

    internal static long? Count(long? value) => value is >= 0 ? value : null;

    private static (decimal? Cost, int? Version) Price(Profile profile, string? model, ProviderCallRecord call)
    {
        if (profile.Auth == ProviderDefinition.ChatGptAuth || profile.Cost == "subscription" || profile.IsHarness)
        {
            return default;
        }

        if (call.ReportedCostUsd is >= 0)
        {
            return (call.ReportedCostUsd, null);
        }

        // A provider body override can silently target another model. Never persist an expanded extra as an identifier.
        if (profile.Pricing is not { } rates || model is null || model != profile.Model || profile.Extras?.ContainsKey("model") == true ||
            call.InputTokens is not (>= 0 and { } input) || call.OutputTokens is not (>= 0 and { } output))
        {
            return default;
        }

        var readRate = rates.CachedInput ?? rates.Input;
        var writeRate = rates.CacheWrite ?? rates.Input;
        var reads = call.CachedInputTokens ?? 0;
        var writes = call.CacheWriteTokens ?? 0;
        if (reads < 0 || writes < 0 || reads > input || writes > input - reads ||
            (call.CachedInputTokens is null && readRate != rates.Input && writes < input) ||
            (call.CacheWriteTokens is null && writeRate != rates.Input && reads < input))
        {
            return default;
        }

        // Both cache counters are subsets of input. Reasoning is already included in output.
        var fresh = input - reads - writes;
        var dollars = (fresh * rates.Input + reads * readRate + writes * writeRate + output * rates.Output) / 1_000_000m;
        return (dollars, rates.Version);
    }
}
