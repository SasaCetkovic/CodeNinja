using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>Projects frozen tool-round facts between function invocation and repair, never into a tool's output.</summary>
internal sealed partial class ModelMeterChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    // FICC emits the results before sending its own history. Match that history by object identity, not by
    // potentially reused call ids. The separately committed tool message carries the snapshot for later turns.
    private readonly ConditionalWeakTable<FunctionResultContent, string> _live = new();

    public void Capture(Session session, int round, FunctionResultContent lastResult, ChatMessage committed)
    {
        var snapshot = session.Usage.ForAgent(session.SessionId);
        var block = Format(round, session.CurrentProfile.ContextWindow, snapshot);
        (committed.AdditionalProperties ??= new AdditionalPropertiesDictionary())[ProtocolClientSupport.RuntimeUsageKey] = block;
        _live.AddOrUpdate(lastResult, block);
    }

    internal static string Format(int round, int? window, UsageSnapshot usage)
    {
        var input = usage.LastInputTokens?.ToString(CultureInfo.InvariantCulture) ?? "?";
        var limit = window is > 0 ? window.Value.ToString(CultureInfo.InvariantCulture) : "?";
        var cache = !usage.MissingHistory && usage.CacheSamples == usage.Calls && usage.CachePercent is { } share
            ? share.ToString("0.#", CultureInfo.InvariantCulture) : "?";
        var cost = usage.CompleteCostUsd?.ToString("0.############################", CultureInfo.InvariantCulture) ?? "?";

        return FormattableString.Invariant($"<runtime-usage round=\"{round}\" last_input_tokens=\"{input}\" window_tokens=\"{limit}\" cache_read_pct=\"{cache}\" estimated_api_usd=\"{cost}\"/>");
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        return base.GetResponseAsync(Project(messages), options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        return base.GetStreamingResponseAsync(Project(messages), options, cancellationToken);
    }

    private IEnumerable<ChatMessage> Project(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            yield return message;

            if (message.Role != ChatRole.Tool || message.Contents.LastOrDefault() is not FunctionResultContent result)
            {
                continue;
            }

            var block = _live.TryGetValue(result, out var live) ? live : RestoredBlock(message);
            if (block != null)
            {
                yield return new ChatMessage(ChatRole.User, block)
                {
                    AdditionalProperties = new AdditionalPropertiesDictionary { [ProtocolClientSupport.RuntimeUsageKey] = true }
                };
            }
        }
    }

    private static string? RestoredBlock(ChatMessage message)
    {
        if (message.AdditionalProperties?.TryGetValue(ProtocolClientSupport.RuntimeUsageKey, out var value) != true)
        {
            return null;
        }

        var block = value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };

        // The grammar is ASCII only; malformed session metadata must not become arbitrary user text.
        return block is { Length: <= 256 } && MeterBlock().IsMatch(block) ? block : null;
    }

    [GeneratedRegex("""\A<runtime-usage round="[0-9]+" last_input_tokens="(?:[0-9]+|\?)" window_tokens="(?:[0-9]+|\?)" cache_read_pct="(?:[0-9]+(?:\.[0-9]+)?|\?)" estimated_api_usd="(?:[0-9]+(?:\.[0-9]+)?|\?)"/>\z""")]
    private static partial Regex MeterBlock();
}
