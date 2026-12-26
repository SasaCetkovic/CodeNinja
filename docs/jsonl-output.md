# JSON Lines output

Pass `--output-format jsonl` to a one-shot run (`-p` / `--prompt`, or a prompt piped on stdin) to stream structured events to stdout as JSON Lines. This lets scripts and CI follow tool calls, sub-agents, and token usage without parsing human-readable stderr output. The default, `--output-format text`, prints only the final answer to stdout.

```bash
codeninja -p "Read README.md and tell me its first heading" --output-format jsonl | jq -c .type
```

The flag accepts `text` or `jsonl` (case-insensitive). Passing another value, or using `jsonl` without a one-shot prompt, prints an error to stderr and exits with code `2`.

Only stdout changes. Stderr, session files, and diagnostics logs keep their usual formats, and exit codes match text mode: `0` on success (or an achieved [goal](#goal)), `1` on a turn or provider failure, cancellation, or an impossible or paused goal, and `2` on usage, config, or prerequisite errors (including `-p "/goal"` without a valid condition or with a condition over 4,000 characters). Tool calls blocked by the mode gate or a hook do not fail the run.

For bidirectional editor sessions use [`codeninja acp`](acp.md) instead. Its JSON-RPC messages are a separate protocol, with no JSONL event stream or raw reasoning.

## Stream format

Each line on stdout is one compact UTF-8 JSON object ending in `\n`, with internal newlines escaped. Every object has a `type` field and camelCase keys. Lines are written atomically: concurrent tool calls and sub-agents can interleave across lines, but two objects never mix on one line.

The stream has its own schema version in `start.schemaVersion` (currently `1`), unrelated to session files and diagnostics logs. Readers should ignore unknown event types, fields, and `outcome` values.

## Events

| `type` | Fields | When emitted |
| --- | --- | --- |
| `start` | `schemaVersion` (`1`), `sessionId`, `profile` (settings name), `mode` (`ask`, `plan`, `edit`) | Once at startup, before `SessionStart` hooks. |
| `toolCall` | `id`, `name`, `input` (arguments object after any `PreToolUse` `updatedInput`), `agentId` (children) | When a call starts, or right before `toolResult` if it never ran. |
| `toolResult` | `id`, `outcome` (`succeeded`, `failed`, `blockedByGate`, `blockedByHook`, `stoppedRepeated`, `notExecuted`), `result` (text returned to the model), `agentId` (children) | When a call finishes, or when an unexecuted call's round is saved. |
| `assistant` | `text` (may be empty), `reasoning` (string or `null`) | Once per committed root model response. |
| `subagentStart` | `agentId`, `parentCallId` (`Agent` call `id`, or `null` for wake runs), `description`, `profile` (profile name for CodeNinja and [harness profiles](../README.md#harness-profiles); runner name such as `claude` or `codex` for [external runners](../README.md#external-runners-claude-agy-codex-and-opencode)), `wokenBy` (chat message id, wake runs only) | When a sub-agent starts an `Agent` run or a wake run. |
| `subagentFinish` | `agentId`, `outcome` (`completed`, `canceled`, `failed`), `toolCalls` (executed call count; excludes `notExecuted`) | When a started sub-agent run finishes. |
| `usage` | `model`, `outcome` (`ok`, `error`), `finishReason`, `inputTokens`, `cachedInputTokens`, `outputTokens`, `reasoningTokens`, `agentId` (children), `cacheWriteTokens`, `costUsd`, `rateVersion`, `requestId`, `sessionId`, `profile`, `provider`, `purpose` | Once per provider request, including errors, repairs, goal checks, question forks and handoff notes. |
| `handoff` | `file` (project-relative path), `from` (old `sessionId`), `to` (new `sessionId`) | On [automatic handoff](../README.md#automatic-handoff), after both session files link and before the new session emits events. |
| `goal` | `verdict` (`met`, `notMet`, `impossible`), `reason` (may be empty), `turns` (checked turns so far, inclusive) | After each goal check that returns a verdict (see [Goal](#goal)). |
| `questionAsked` | `agentId`, `callId` (`RequestInput` call `id`), `question` | When a sub-agent's [`RequestInput`](../README.md#asking-questions) submits a question to a fork of main. |
| `questionResolved` | `agentId`, `callId`, `source` (`fork`, `default`, `none`, `canceled`), `answer` (string for `fork` and `default`; `null` for `none` and `canceled`) | When that question settles, before the call's `toolResult`. |
| `result` | `text` (final answer; may be empty) | Final event when the run succeeds. |
| `error` | `message`, `canceled` (`true` on cancellation) | Final event when the run fails or is canceled. |

### Field details

- `toolCall.id` and `toolResult.id` carry the model-assigned call id so you can pair calls with results. For a resolved [MCP discovery](mcp.md#on-demand-discovery) call, `toolCall.name` is the canonical operation alias and `input` is the inner arguments object, not the `McpCall` envelope. There is only one pair of events.
- `toolResult.outcome`: `failed` covers invalid arguments, tool errors, timeouts, and canceled calls (`error: canceled`). `blockedByGate` and `blockedByHook` cover mode-gate refusals and `PreToolUse`/`PostToolUse` blocks. `stoppedRepeated` skips a call after `loopLimit` identical consecutive calls. `notExecuted` marks a call that never ran (at `tools.maxIterations`, during handoff notes, or when the turn ended after sibling calls ran), always with `result` set to `"error: not executed"`. Both `stoppedRepeated` and `notExecuted` emit `toolCall` right before `toolResult`.
- `toolResult.result` holds the exact text returned to the model: tool output (truncated to `tools.maxResultChars` with its spill-file note unless exempt, such as `Skill` or `Read` with `full: true`; see [Tool output truncation](../README.md#tool-output-truncation)), syntax feedback, hook context, and any unread `<cn-context kind="chat">` messages or resolved [question records](../README.md#asking-questions). `notExecuted` calls leave chat messages unread.
- `usage` reflects what the provider reported: `model` is the requested model id, and unreported or negative token counts are `null`. `cachedInputTokens` (reads) and `cacheWriteTokens` are subsets of `inputTokens`; `reasoningTokens` are part of `outputTokens`. Don't add them to the totals. Anthropic's separate fresh input, cache creation and cache read counters are normalized to inclusive input. A missing fresh input count isn't a cache denominator. For combined cache share, divide summed reads by summed input over the same requests with both counts and a positive, valid denominator.
- `costUsd` is the provider's explicit `usage.cost_usd` or a per-request estimate from that [profile's versioned rates](model-profiles.md#session-usage-and-api-pricing). `rateVersion` identifies the configured rate when used; otherwise it is `null`. `costUsd: null` means unknown, **not** free. In particular there is no subscription-bill estimate. Display a subtotal as partial if any request is unpriced or an external child lacks usage.
- `requestId` is a CodeNinja-generated UUID for one request, `sessionId` identifies the root session, and `profile` and `provider` identify the settings used for that request. `purpose` is `turn`, `repair`, `goal`, `handoff`, `questionFork` or `chatFork`. Goal checks and sub-agent question forks emit `usage` without an `assistant` event; a question fork carries the asking child's `agentId` with main's profile and model. The first rejected attempt remains `turn`; the repeated request is `repair`. Transport retries before streaming are not separate events. Failed streams can report usage; requests cut off by Ctrl+C emit no `usage`.
- The accounting fields are additive in schema version 1. Older streams (including the abbreviated examples below) may omit them. No extra event is emitted. `--resume` emits only new requests, not saved totals. A handoff's notes request belongs to the old `sessionId`; group by the new ID from `handoff.to` for fresh totals. Interactive `/usage` also includes earlier requests from the same session's `<sessionId>.usage` file.
- `questionResolved.source` records where the answer came from: `fork` (a fork of main answered), `default` (the fork recommended a default), `none` (no default, invalid verdict, or failed fork request, so the child decides), or `canceled` (Ctrl+C). Because one-shot runs have no interactive [question pane](../README.md#the-question-pane), `operator` never appears here, and Jev's [`input.escalate`](jev.md#inputescalate) and [`input.reply`](jev.md#inputreply) do not run.
- `error.message` holds the turn, provider, or handoff failure reason, a blocking `UserPromptSubmit` hook reason, `Turn canceled.`, `Handoff canceled.`, `Exited on Ctrl+C.`, `the run reached context.maxHandoffs (<N>) and cannot hand off again`, `goal impossible` (with `: <reason>` when present), or `goal paused: <why>`.

## Root and sub-agent events

Root events omit `agentId`. Every `toolCall`, `toolResult`, `usage`, `questionAsked`, and `questionResolved` event from a sub-agent includes `agentId` (`<parentId>.<n>`). Key children by their full `agentId` rather than the `<n>` suffix shown on stderr (`Agent <n>:`), because `<n>` is only unique within one session and can restart after an automatic handoff.

Sub-agents never emit `assistant` events; a child's final answer appears in the parent's `Agent` `toolResult`.

External runners and [harness profiles](../README.md#harness-profiles) do not emit child `usage`, `toolCall`, or `toolResult` events. They emit only `subagentStart` and `subagentFinish`, with `toolCalls` set to the count reported by the external CLI. One-shot runs always invoke Claude children via `claude -p`, never as [interactive claude children](../README.md#interactive-claude-children).

A CodeNinja child stays alive after its `Agent` call and can be woken by a [session chat](../README.md#session-chat) mention. Each wake run emits another `subagentStart` and `subagentFinish` for the same `agentId`, with `parentCallId: null`, `wokenBy` set to the triggering message id, and no parent `toolResult`. Wake runs execute concurrently with other work, so their events can interleave with root events. Parsers that link `subagentStart` to a parent `Agent` `toolCall` must accept `parentCallId: null` as an additional run of that child. In one-shot runs, an agent's mention of `main` can reach the root in a tool result, but never wakes it or triggers an interactive chat side reply, even during long-running `Agent` calls. `RequestInput` still works.

## Ordering and termination

- Nothing is written before `start`. Startup errors or a Ctrl+C before `start` leave stdout empty. Once `start` is written, the stream always finishes with a single `result` or `error` event and nothing after it. A Ctrl+C during shutdown after `result` writes nothing and exits `0` (or `1` after `error`).
- For each root response, `usage` is emitted once streaming finishes (before tool execution), followed by `assistant` (omitted on rejected repair attempts), then each `toolCall` before its `toolResult`. Unexecuted (`notExecuted`) calls follow the executed calls of that response, and come before `subagentFinish` for children. If a turn fails or is canceled before any call in its last response runs, that response is discarded and emits no tool events. An empty final reply after a tool round is [repaired or fails](#empty-replies); the tool round is not returned as the answer.
- Sub-agent calls follow `Agent` `toolCall` -> `subagentStart` -> child events -> `subagentFinish` -> `Agent` `toolResult`. An `Agent` call that fails before launching a child emits no `subagentStart`. Before emitting `result` or `error`, the run waits for active wake runs to finish; Ctrl+C while waiting cancels them and ends with `error` (`Turn canceled.`, `canceled: true`).
- Sub-agent `RequestInput` calls follow `toolCall` -> `questionAsked` -> fork `usage` (unless canceled) -> `questionResolved` -> `toolResult`, all tagged with the child's `agentId`. Question forks use main's tool settings for prompt caching, but never execute tools. A fork reply containing a tool call resolves with source `none` and emits no nested `toolCall` or `toolResult`. Question forks run one at a time, so a second child's `questionAsked` can arrive before an earlier child's `questionResolved`. Blank questions and root calls (blocked by the mode gate) emit no question events.

Example of a one-shot run that reads a file and answers:

```
{"type":"start","schemaVersion":1,"sessionId":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77","profile":"fireworks/kimi-k3","mode":"ask"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"tool_calls","inputTokens":5120,"cachedInputTokens":0,"outputTokens":40,"reasoningTokens":null}
{"type":"assistant","text":"","reasoning":"I should read it."}
{"type":"toolCall","id":"call_1","name":"Read","input":{"file_path":"/work/README.md"}}
{"type":"toolResult","id":"call_1","outcome":"succeeded","result":"1\t# CodeNinja\n..."}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":5300,"cachedInputTokens":5120,"outputTokens":12,"reasoningTokens":null}
{"type":"assistant","text":"The title is CodeNinja.","reasoning":null}
{"type":"result","text":"The title is CodeNinja."}
```

Example of a root `ChatPost` waking a sub-agent, which replies via `ChatPost`:

```
{"type":"toolCall","id":"call_7","name":"ChatPost","input":{"text":"please check","mentions":["agent-1"]}}
{"type":"toolResult","id":"call_7","outcome":"succeeded","result":"posted message #1 as main; it is stored, not yet read."}
{"type":"subagentStart","agentId":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77.1","parentCallId":null,"description":"inspect repository","profile":"fireworks/kimi-k3","wokenBy":1}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"tool_calls","inputTokens":4100,"cachedInputTokens":0,"outputTokens":30,"reasoningTokens":null,"agentId":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77.1"}
{"type":"toolCall","id":"call_8","name":"ChatPost","input":{"text":"done checking","mentions":["main"]},"agentId":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77.1"}
{"type":"toolResult","id":"call_8","outcome":"succeeded","result":"posted message #2 as agent-1; it is stored, not yet read.","agentId":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77.1"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":4180,"cachedInputTokens":4100,"outputTokens":5,"reasoningTokens":null,"agentId":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77.1"}
{"type":"subagentFinish","agentId":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77.1","outcome":"completed","toolCalls":1}
```

## Stop-hook continuations

When a blocking `Stop` hook continues a run ([Hook input and output](../README.md#hook-input-and-output)), the continuation's `usage`, `assistant`, `toolCall`, and `toolResult` events follow the previous turn's `assistant` event directly. There is no marker event, no second `start`, and no event for the hook's reason (user prompts are never streamed).

Continuations stop after `hooks.maxStopContinuations` (default `3`, resetting after each automatic handoff). Hitting the cap ends normally with `result` (carrying the latest continuation's answer) and exit code `0`; only the diagnostics log records `cap_reached`. A continuation that fails or is canceled ends with `error`, and one that triggers a handoff follows the [Handoff](#handoff) flow. A blocking `SubagentStop` hook continues only that child, emitting more events under its `agentId` before `subagentFinish`.

## Empty replies

A normal stop without visible text or tool calls (including whitespace or reasoning alone) retries **only the pending provider request**, up to twice within `tools.maxRepairs` (default `2`; `0` disables repairs). Earlier completed tool rounds stay committed. Each completed request emits `usage`, even if CodeNinja discards its reply. `usage.outcome: "ok"` means the stream completed, not that the reply was usable. For example, an empty reply followed by an answer emits `start`, `usage` (`turn`), `usage` (`repair`), `assistant`, `result`.

Exhaustion ends with `error` (`message` includes `empty reply`, `canceled: false`) and exit `1`, not an empty success or a synthetic tool call. Cancellation stops recovery. A valid tool-only reply is not empty. Refusals, filters, length limits and interrupted streams do not get empty-reply retries. A filtered or length-limited response without usable text fails; partial tool calls from these responses never execute. This includes Chat Completions gateways forwarding `max_tokens`, `max_output_tokens` or `model_context_window_exceeded` as a finish reason, not a rejection of the pending request. Malformed tool calls still use their own repair and `InvalidToolCall` handling within the same repair budget.

The session diagnostics log, **not stdout**, records `kind: "recovery"` with `cause` (for example `emptyReply` or `contextOverflow`), one-based `attempt` and `disposition` (for example `retry`, `accepted`, `exhausted`, `handoff` or `declined`). These records contain neither provider bodies nor discarded reasoning. No new JSONL event or schema version is required.

## Handoff

When context fills up during a one-shot run in a trusted project, [automatic handoff](../README.md#automatic-handoff) continues in a fresh session inside the same stream. `start` is not repeated; each subsequent session id appears in `handoff.to`.

A recognized context rejection emits `usage` (`outcome: "error"`) and no `assistant`. CodeNinja skips the notes request if the transcript is already too large. If a notes request itself overflows, its `usage` still appears, without an `assistant`. Either way, the handoff file contains the recorded task, latest user instructions, changes and command history with a missing-notes explanation. Recovery continues from that file, not by running the original turn again. Completed calls and results stay in the old session and have no duplicate tool events.

Around a handoff, the stream emits the old session's final round, then the handoff-notes request's `usage` and `assistant` (omitted if notes were skipped; any tool calls made during notes emit `toolCall` and a `notExecuted` `toolResult`), then `handoff`, then the fresh session's events:

```
{"type":"toolResult","id":"call_7","outcome":"succeeded","result":"..."}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":851200,"cachedInputTokens":850000,"outputTokens":310,"reasoningTokens":null}
{"type":"assistant","text":"### Decisions\n...","reasoning":null}
{"type":"handoff","file":".agents/handoffs/20261005T130405Z-fix-login.md","from":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77","to":"019a04c1-2d8e-7f1b-8c3a-9e0d4f6a2b11"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"tool_calls","inputTokens":9100,"cachedInputTokens":5120,"outputTokens":52,"reasoningTokens":null}
```

After `context.maxHandoffs` handoffs (default `3`; `0` disables automatic handoff), `context.handoffPercent` no longer triggers a handoff and the run continues in the current session. If the provider then rejects a request as too long, the stream ends with `error` and exit code `1`. In [restricted projects](security.md) there is no handoff, even when a threshold is set: a rejection ends with `error` and exit code `1` without writing a handoff file.

## Goal

Running `-p "/goal <condition>"` executes a [goal](../README.md#goals) loop inside a single stream with one `start`. One-shot `--resume` on a session with an active goal runs checks the same way, and automatic handoffs carry the goal into the fresh session.

After each completed turn (including its `Stop` continuations), CodeNinja runs a goal check with `tool_choice: "none"`. The check emits `usage` followed by `goal` when it returns a verdict; failed, canceled, or verdict-less checks emit no `goal` event.

- `notMet` runs another turn (its continuation prompt is not streamed).
- `met` ends the run with `result` (the last turn's answer) and exit code `0`.
- `impossible` or a pause (such as 3 consecutive turns with no tool call, a failed or canceled check, or no verdict) ends the run with `error` and exit code `1`.

Snippet showing a `notMet` check, a follow-up turn, and a `met` verdict:

```
{"type":"assistant","text":"I read notes.txt.","reasoning":null}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":5420,"cachedInputTokens":5300,"outputTokens":30,"reasoningTokens":null}
{"type":"goal","verdict":"notMet","reason":"The answer does not give the line count.","turns":1}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":5460,"cachedInputTokens":5300,"outputTokens":8,"reasoningTokens":null}
{"type":"assistant","text":"notes.txt has one line.","reasoning":null}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":5560,"cachedInputTokens":5460,"outputTokens":25,"reasoningTokens":null}
{"type":"goal","verdict":"met","reason":"The answer states that notes.txt has one line.","turns":2}
{"type":"result","text":"notes.txt has one line."}
```
