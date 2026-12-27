# Model-facing usage meter

`context.modelMeter` is an experiment, **off by default**. The terminal meter, warnings, `/context`, `/usage`, accounting, and automatic handoff work without it. Only turn it on if you're comfortable sending these usage figures to your providers in the conversation.

```json
{ "context": { "modelMeter": true } }
```

Enable it with a JSON boolean in [settings](../README.md#settings) (quoted strings like `"false"` are invalid) or run `/config context.modelMeter true`, then restart. `/config context.modelMeter` shows the configured value and layer. Local settings override trusted project settings, which override user settings; restricted startup ignores project layers. To disable it, set the effective value to `false` and restart; `--unset` only clears that layer and can expose `true` from another.

## What the provider sees

After a tool-result batch (including any delivered steering or chat), CodeNinja adds one block for the whole batch on the next ordinary request: three simultaneous tools still produce one block. It makes no meter-only request (and no extra call for a final answer), adds no tool, and leaves prompts, tool results, and system instructions unchanged.

```text
<runtime-usage round="1" last_input_tokens="1000" window_tokens="10000" cache_read_pct="80" estimated_api_usd="0.0018"/>
```

Each block is ASCII and at most 256 UTF-8 bytes **before** JSON escaping and message framing. It carries numeric runtime facts, not user instructions, and never includes prompts, paths, credentials, profile identifiers, tool arguments, or policy. Chat Completions sends a separate `user` message after the tool results, Responses sends a `user` input after them, and Anthropic Messages appends a text block after the tool results in the same user message without starting a new turn.

Some Chat Completions templates require tool results to be followed directly by an assistant message. Leave the meter off with those templates. Rejection fails the request; CodeNinja won't silently retry without the meter or repeat the tools.

| Field | Meaning |
| --- | --- |
| `round` | Completed tool batch number in the current turn, starting at 1. Repairs don't increment it; a new prompt starts a new turn. |
| `last_input_tokens` | Provider-reported input for the agent's most recent successful turn or repair request, including cached input (no tokenizer fallback). Failed requests can add charges but don't replace this measurement. **Not** the next request's size: it predates the new response, tool results, steering, and meter. |
| `window_tokens` | Active profile's configured `contextWindow` at this point, not a measured limit or remaining token count. |
| `cache_read_pct` | Session cache reads as a percentage of this agent's total input, rounded to one decimal place (cache writes aren't hits). Needs complete history and valid paired measurements with positive input for every recorded call. |
| `estimated_api_usd` | Cumulative estimated API cost in USD for this agent, including repairs. Needs complete history and a known price or provider-reported cost for every recorded call. Not a bill, spending cap, or subscription estimate. |

`?` means unknown, distinct from a known zero. Unlike [the local usage report](model-profiles.md#session-usage-and-api-pricing), the block never substitutes partial percentages or subtotals. Missing provider counters, unpriced profiles, cancellations, ledger gaps, and third-party window limits restrict what CodeNinja can know. Cost and cache figures use each agent's own ledger (including attributed auxiliary requests), and child calls don't change the parent's input, cache, or cost figures. The setting applies to native child agents, not external runners.

## History and privacy

Each block is frozen once in transcript metadata (not as user input or an extra turn) and reused unchanged. Retries keep the same block even if a failed attempt changed accounting, and resuming never reprices, regenerates, or duplicates old blocks. Profile changes affect new blocks only, earlier unmetered exchanges aren't backfilled, and an interrupted, partially answered batch gets no block.

While enabled, **any provider receiving the history sees earlier blocks**, including after switching profiles, resuming, or forking a child (a fork's new blocks still use only its own ledger). Goal checks, handoff-note requests, and side forks can replay prior blocks but don't create new ones. CodeNinja doesn't send the ledger itself or configured prices, though a model can still quote a block, so treat saved sessions and request captures accordingly.

Turning the setting off stops sending saved blocks, but doesn't delete transcript metadata, recall data already sent, or strip quotes from conversation text. Toggling it can change a resumed request's cached prefix; leaving it steady keeps earlier blocks fixed, though providers can still invalidate caches for other reasons. Extra framing and replayed history use context space and can increase cost.

## Offline comparison

Build the CLI and run:

```sh
python3 -B tests/evals/run.py offline --experiment meter --out tests/evals/out/paired/meter
```

In the [controlled rehearsal](../tests/evals/README.md#controlled-rehearsals) against a scripted Chat Completions endpoint, six paired tasks passed on both sides (22 requests each, no retries, 16/16 prior prefixes intact). Request bodies grew by 4,506 bytes (165,241 off vs. 169,747 on across 22 block appearances, counting replay). Because token counts were scripted and cost was unknown, this checks placement and wire overhead only, **not** real cache hits, model quality, or spend.
