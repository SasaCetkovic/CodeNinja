# Model-facing usage meter

`context.modelMeter` is an experiment, **off by default**. The terminal meter, warnings, `/context`, `/usage`, accounting and automatic handoff work without it. Enable it only if the selected providers may see these usage figures as part of the conversation.

```json
{ "context": { "modelMeter": true } }
```

Set a JSON boolean in [settings](../README.md#settings) or run `/config context.modelMeter true`, then restart. `/config context.modelMeter` shows the configured value and layer. A trusted project's settings can override user settings; local settings take precedence. Restricted startup ignores project layers. To opt out, set the effective value to `false` and restart. `--unset` removes that layer's override, which can reveal another layer's `true`. A quoted string such as `"false"` is invalid.

## What the provider sees

CodeNinja adds one separate block after the **entire** tool-result batch, including any delivered steering or chat, on the next ordinary request. Three simultaneous tools produce one block, not three. There is no meter-only request, new tool, change to a tool result, edit to a prompt or change to the system instructions. A final answer needs no extra call. Example:

```text
<runtime-usage round="1" last_input_tokens="1000" window_tokens="10000" cache_read_pct="80" estimated_api_usd="0.0018"/>
```

Each block is ASCII, at most 256 UTF-8 bytes **before** JSON escaping and message framing. These are numeric runtime facts, not user instructions. The block contains no prompt, paths, credentials, profile identifiers, tool arguments or policy. Chat Completions sends a separate `user` message after the matching `tool` messages. Responses sends a `user` input after the `function_call_output` items. Anthropic Messages appends a text block after the `tool_result` blocks of the same user message; the meter does not start a new turn for signed thinking replay.

| Field | Meaning |
| --- | --- |
| `round` | Completed tool batch number, starting at 1 in each turn. Repairs do not increment it. A continuation with a new prompt starts a new turn. |
| `last_input_tokens` | Provider-reported input to the agent's most recent turn or repair request, including cached input. **Not** the size of the next request: it predates the new response, results, steering and meter. No tokenizer fallback. |
| `window_tokens` | Active profile's configured `contextWindow` at this boundary, not a measured limit or a count of remaining tokens. |
| `cache_read_pct` | This agent's session cache reads divided by its summed input, as a percentage rounded to one decimal place. Requires valid paired measurements with positive input for every recorded call and complete history. Cache writes aren't hits. |
| `estimated_api_usd` | This agent's cumulative estimated API cost in USD, only with complete history and a known price or provider-reported cost for every recorded call. Includes repairs. Not a bill, spending cap or subscription estimate. |

`?` means unknown. Unlike [the local usage report](model-profiles.md#session-usage-and-api-pricing), the block never substitutes partial percentages or subtotals. Costs and cache figures use that agent's ledger, including any auxiliary requests attributed to it. A child's calls do not change the parent's input, cost or cache figures. The same setting applies to native child agents; external runners don't participate. Missing provider counters, unpriced profiles, cancellations, gaps in the saved ledger and third-party window limits constrain what can be known. A known zero is different from `?`.

## History and privacy

CodeNinja freezes the text once, recording it as `cn.runtimeUsage` metadata on the committed tool message, not as editor input or an extra transcript turn. Each request projects the frozen blocks in place. Retries reuse the same block even if a failed attempt changed accounting. Resuming does not reprice, regenerate or duplicate old blocks. A profile change affects new snapshots only. No blocks are backfilled for legacy or previously unmetered exchanges. A partially answered batch saved on interruption does not get a block.

When enabled, **any provider receiving that history can see earlier blocks**, including after switching profiles, resuming, or sharing history with a forked child. A fork's own new blocks use only its own ledger. Goal checks, handoff-note requests and side forks can replay prior blocks but do not create new ones. The setting does not send the ledger itself or configured prices. It does not prevent a model from quoting a block. Treat saved sessions and any request captures accordingly.

Opting out also stops projecting saved blocks. It does not delete metadata from existing transcripts, recall data already sent, or remove quotes in ordinary conversation text. Toggling the setting can therefore change a resumed request's cached prefix. Steady-state projection keeps earlier blocks fixed; a provider can still invalidate its cache for other reasons. Message framing and repeated history consume space and may increase cost.

## Offline comparison

Run `python3 -B tests/evals/run.py offline --experiment meter --out tests/evals/out/paired/meter` after building the CLI. The [controlled rehearsal](../tests/evals/README.md#controlled-rehearsals) kept the standard harness, `glm` prompt and high-effort `glm-5.3` profile fixed against a scripted Chat Completions endpoint. Six paired tasks passed on both sides, with 22 requests per side, no retries, and 16/16 prior prefixes intact. Recorded request bodies totaled 165,241 bytes off and 169,747 bytes on (+4,506 bytes; 22 block appearances counting replay). Each side reported 800 cached and 2,110 fresh input tokens; those counters are scripted and cost was unknown. This verifies placement and wire overhead, **not** an effect on real cache hits, model quality or spend. The default stays off.
