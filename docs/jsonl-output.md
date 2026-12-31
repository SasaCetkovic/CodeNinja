# JSON Lines output

Pass `--output-format jsonl` to a one-shot run (`-p` / `--prompt`, or a prompt on stdin) to stream events on stdout as JSON Lines instead of the default `--output-format text` (final answer only).

```bash
codeninja -p "Read README.md and tell me its first heading" --output-format jsonl | jq -c .type
```

The flag accepts `text` or `jsonl` (case-insensitive on the regular CLI). Any other value, or `jsonl` without a one-shot prompt, prints an error to stderr and exits `2`. If stdin is a terminal and you omit `-p`, CodeNinja rejects `jsonl` before creating a worktree or starting [Docker](isolation.md), even if you pipe stdout.

Only stdout changes; stderr, session files, and diagnostics logs keep their usual formats. Exit codes match text mode: `0` on success or an achieved [goal](#goal) (tool calls blocked by the mode gate or a hook don't fail the run), `1` on turn or provider failure, cancellation, or an impossible or paused goal, and `2` on usage, config, or prerequisite errors (including `-p "/goal"` without a valid condition or with one over 4,000 characters). For bidirectional editor sessions, use [`codeninja acp`](acp.md) (a separate JSON-RPC protocol with no JSONL stream or raw reasoning).

## Stream format

Each stdout line is one compact JSON object terminated by `\n` (internal newlines escaped), with camelCase keys and a `type` field. Pipes and redirected files receive UTF-8 without a byte order mark, regardless of the console code page. CodeNinja flushes each event and writes lines atomically: concurrent tool calls and sub-agents interleave across lines, never within one.

`start.schemaVersion` (currently `1`) versions this stream independently of session files and diagnostics logs. Ignore unknown event types, fields, and `outcome` values.

## Events

| `type` | Fields | When emitted |
| --- | --- | --- |
| `start` | `schemaVersion` (`1`), `sessionId`, `profile` (settings name), `mode` (`ask`, `plan`, `edit`) | Once at startup, before `SessionStart` hooks. |
| `toolCall` | `id`, `name`, `input` (arguments object after any `PreToolUse` `updatedInput`), `agentId` (children) | When a call starts, or right before `toolResult` if it never ran. |
| `toolResult` | `id`, `outcome` (`succeeded`, `failed`, `blockedByGate`, `blockedByHook`, `stoppedRepeated`, `notExecuted`), `result` (text returned to the model), `agentId` (children) | When a call finishes, or after a response's executed calls if unexecuted. |
| `assistant` | `text` (may be empty), `reasoning` (string or `null`) | Once per committed root model response. |
| `subagentStart` | `agentId`, `parentCallId` (`Agent` call `id`, or `null` for wake runs), `description`, `profile` (profile name for CodeNinja and [harness profiles](../README.md#harness-profiles); runner name like `claude` or `codex` for [external runners](../README.md#external-runners-claude-agy-codex-and-opencode)), `wokenBy` (chat message id, wake runs only) | When a sub-agent starts an `Agent` run or wake run. |
| `subagentFinish` | `agentId`, `outcome` (`completed`, `canceled`, `failed`), `toolCalls` (executed call count; excludes `notExecuted`) | When a started sub-agent run finishes. |
| `usage` | `model`, `outcome` (`ok`, `error`), `finishReason`, `inputTokens`, `cachedInputTokens`, `outputTokens`, `reasoningTokens`, `agentId` (children), `cacheWriteTokens`, `costUsd`, `rateVersion`, `requestId`, `sessionId`, `profile`, `provider`, `purpose` | Once per provider request (including errors, repairs, goal checks, question forks, and handoff notes). |
| `handoff` | `file` (project-relative path), `from` (old `sessionId`), `to` (new `sessionId`) | On [automatic handoff](../README.md#automatic-handoff), after both session files link and before the new session emits events. |
| `goal` | `verdict` (`met`, `notMet`, `impossible`), `reason` (may be empty), `turns` (checked turns so far, inclusive) | After each goal check that returns a verdict (see [Goal](#goal)). |
| `questionAsked` | `agentId`, `callId` (`RequestInput` call `id`), `question` | When a sub-agent's [`RequestInput`](../README.md#asking-questions) sends a question to a fork of main. |
| `questionResolved` | `agentId`, `callId`, `source` (`fork`, `default`, `none`, `canceled`), `answer` (string for `fork`/`default`; `null` for `none`/`canceled`) | When that question settles, before the call's `toolResult`. |
| `result` | `text` (final answer; may be empty) | Final event on success. |
| `error` | `message`, `canceled` (`true` on cancellation) | Final event on failure or cancellation. |

### Field details

- `toolCall.id` / `toolResult.id`: model-assigned ID pairing a call with its result. Resolved [MCP discovery](mcp.md#on-demand-discovery) calls emit one pair using the canonical operation alias as `name` and the inner arguments object as `input`, not the `McpCall` envelope.
- `toolResult.outcome`: `failed` (invalid arguments, tool errors, timeouts, canceled calls with `error: canceled`), `blockedByGate` (mode gate), `blockedByHook` (`PreToolUse`/`PostToolUse`), `stoppedRepeated` (skipped after `loopLimit` identical consecutive calls), `notExecuted` (never ran: `tools.maxIterations`, handoff notes, or turn ended after sibling calls ran; `result` is `"error: not executed"`). Both `stoppedRepeated` and `notExecuted` emit `toolCall` right before `toolResult`.
- `toolResult.result`: exact text returned to the model, including tool output, syntax feedback, hook context, unread `<cn-context kind="chat">` messages, and resolved [question records](../README.md#asking-questions). `notExecuted` calls leave chat messages unread.
- [Tool output truncation](../README.md#tool-output-truncation) limits excerpts to `tools.maxResultChars` UTF-16 code units without splitting surrogate pairs. The spill-file note reports the actual length kept. Exemptions include `Skill` and `Read` with `full: true`.
- `usage.model` is the requested model ID before body overrides, falling back to the profile's model when the client provides no ID. It doesn't reveal `extras.model` or identify a gateway's actual backend.
- `usage` tokens: unreported or negative counts are `null`. `cachedInputTokens` (reads) and `cacheWriteTokens` are subsets of `inputTokens`, and `reasoningTokens` is part of `outputTokens` (don't add them to totals). Anthropic's `inputTokens` sums fresh input and reported cache reads and writes; missing cache counters remain `null`, and missing fresh input makes `inputTokens` unknown. Compute aggregate cache share as `sum(cachedInputTokens) / sum(inputTokens)` over requests with both fields and `inputTokens > 0`.
- `costUsd` / `rateVersion`: provider's `usage.cost_usd`, or an estimate from the [profile's versioned rates](model-profiles.md#session-usage-and-api-pricing) (`rateVersion` is set only for estimates, else `null`). `costUsd: null` means unknown, not free (no subscription estimates); treat totals as partial if any request is unpriced or an external child omits `usage`.
- `usage` metadata: `requestId` (generated UUID per request), `sessionId` (root session), `profile` and `provider` (request settings), and `purpose` (`turn`, `repair`, `goal`, `handoff`, `questionFork`, `chatFork`). Rejected first attempts stay `turn` and retries are `repair`; pre-stream transport retries aren't emitted. Failed streams may emit `usage`; Ctrl+C-interrupted requests emit none. Chat Completions and Responses use the last reported value of each cumulative counter, including values sent with an error. A later update that omits a counter doesn't erase it. Goal checks and question forks emit `usage` without `assistant` (question forks carry the asking child's `agentId` with main's `profile` and `model`).
- Accounting fields are additive in schema version 1 and may be absent in older streams (including the abbreviated examples below). `--resume` emits only new requests, not saved totals. A handoff's notes request carries the old `sessionId`; group by `handoff.to` for the new session's totals.
- `questionResolved.source`: `fork` (fork of main answered), `default` (fork recommended a default), `none` (no default, invalid verdict, or failed fork; the child decides), or `canceled` (Ctrl+C). One-shot runs have no interactive [question pane](../README.md#the-question-pane), so `operator` never appears and Jev's [`input.escalate`](jev.md#inputescalate) and [`input.reply`](jev.md#inputreply) don't run.
- `error.message`: turn, provider, or handoff failure reason; blocking `UserPromptSubmit` hook reason; `Turn canceled.`; `Handoff canceled.`; `Exited on Ctrl+C.`; `the run reached context.maxHandoffs (<N>) and cannot hand off again`; `goal impossible` (with `: <reason>` when present); or `goal paused: <why>`.

[Verify](verification.md) uses the normal `toolCall`/`toolResult` pair. Its progress display is not a JSONL event, and a failed, blocked or inconclusive check is a tool outcome, not by itself a failing CLI exit. Session chat issues replay from the separate [chat log](architecture.md#session-chat-issues); there is no issue event type in this stream.

## Root and sub-agent events

Root events omit `agentId`. Sub-agent `toolCall`, `toolResult`, `usage`, `questionAsked`, and `questionResolved` events carry `agentId` (`<parentId>.<n>`). Key children by full `agentId`, not stderr's `<n>` suffix (`Agent <n>:`), since `<n>` is only unique within one session and can restart after a handoff. Sub-agents never emit `assistant`; their final answer lands in the parent's `Agent` `toolResult`.

External runners and [harness profiles](../README.md#harness-profiles) emit only `subagentStart` and `subagentFinish` (no child `usage`, `toolCall`, or `toolResult`), using the external CLI's `toolCalls` count. One-shot runs always use `claude -p` or `agy -p` for those runners, never [interactive panes](../README.md#interactive-claude-and-agy-children).

CodeNinja children stay alive after their `Agent` call and can be woken by [session chat](../README.md#session-chat) mentions. Wake runs execute concurrently (interleaving with root events) and emit another `subagentStart`/`subagentFinish` for the same `agentId`, with `parentCallId: null`, `wokenBy` set to the triggering message ID, and no parent `toolResult`. Mentioning `main` in a one-shot run can reach the root inside a tool result, but never wakes `main` or triggers an interactive chat side reply (even during long `Agent` calls); `RequestInput` still works.

## Ordering and termination

- Nothing is written before `start`; startup errors or an early Ctrl+C leave stdout empty. Once `start` is emitted, the stream ends with one `result` or `error` and nothing after. Ctrl+C during shutdown after `result` writes nothing and exits `0` (`1` after `error`).
- Each root response emits `usage` when streaming finishes (before tools run), `assistant` (omitted on rejected repairs), then each `toolCall` before its `toolResult`. `notExecuted` calls come after the response's executed calls (and before `subagentFinish` for children). If a turn fails or is canceled before any call in its last response runs, that response is discarded with no tool events. An empty final reply after a tool round is [repaired or fails](#empty-replies) rather than returning the tool round.
- Sub-agent runs follow `Agent` `toolCall` -> `subagentStart` -> child events -> `subagentFinish` -> `Agent` `toolResult` (no `subagentStart` if launch fails). Before `result` or `error`, the run waits for active wake runs; Ctrl+C cancels them and ends with `error` (`Turn canceled.`, `canceled: true`).
- Sub-agent `RequestInput` calls follow `toolCall` -> `questionAsked` -> fork `usage` (unless canceled) -> `questionResolved` -> `toolResult`, all with the child's `agentId`. Question forks never run tools (a tool-call reply resolves with `source: "none"` and emits no nested `toolCall` or `toolResult`) and run serially, so another child's `questionAsked` can arrive before an earlier `questionResolved`. Blank questions and root calls (blocked by the mode gate) emit no question events.

One-shot run reading a file and answering:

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

Root `ChatPost` waking a sub-agent that replies via `ChatPost`:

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

When a blocking `Stop` hook continues a run ([Hook input and output](../README.md#hook-input-and-output)), the continuation's `usage`, `assistant`, `toolCall`, and `toolResult` events follow the previous `assistant` directly, with no marker event, second `start`, or hook-reason event (user prompts aren't streamed).

Continuations cap at `hooks.maxStopContinuations` (default `3`, reset on each automatic handoff). Hitting the cap exits `0` with `result` carrying the latest answer; only the diagnostics log records `cap_reached`. Failures or cancellations end with `error`, and handoffs follow [Handoff](#handoff). A blocking `SubagentStop` continues only that child under its `agentId` before `subagentFinish`.

## Empty replies

For Responses, if a message has only empty text deltas, CodeNinja uses the text from `response.output_item.done`. Text already streamed for that message isn't repeated.

On a normal stop with no visible text or tool calls (whitespace or reasoning alone counts; a valid tool-only reply doesn't), CodeNinja retries only the pending provider request, up to twice within `tools.maxRepairs` (default `2`; `0` disables repairs). Earlier tool rounds stay committed. Every completed attempt emits `usage` even when discarded (`usage.outcome: "ok"` means the stream completed, not that the reply was usable); an empty reply followed by an answer emits `start`, `usage` (`turn`), `usage` (`repair`), `assistant`, `result`.

Exhausting retries ends with `error` (`message` includes `empty reply`, `canceled: false`) and exit `1`; cancellation stops recovery. Refusals, filters, interrupted streams, and length limits (including Chat Completions gateways reporting `max_tokens`, `max_output_tokens`, or `model_context_window_exceeded` as `finishReason`) don't get empty-reply retries. Filtered or length-limited responses without usable text fail, and partial tool calls in them never run. Malformed tool calls share the `tools.maxRepairs` budget.

Recovery attempts go to the session diagnostics log, not stdout, as `kind: "recovery"` with `cause` (e.g. `emptyReply`, `contextOverflow`), one-based `attempt`, and `disposition` (e.g. `retry`, `accepted`, `exhausted`, `handoff`, `declined`), without provider bodies or discarded reasoning. If the last retry after an empty reply returns a malformed tool call, `invalidToolCall` marks the fallback to an error result for the model.

## Request recovery

CodeNinja repairs only the pending provider request. It keeps the original instructions, user input and completed tool results. The following actions share `tools.maxRepairs` with [empty replies](#empty-replies) (default `2`; `0` disables repairs):

- **Unsupported options:** If Chat Completions, Responses or Anthropic explicitly rejects `temperature`, `top_p`, `top_k`, `frequency_penalty` or `presence_penalty`, CodeNinja can omit that field for this request. Chat Completions can also drop `stream_options` when its only setting is `include_usage: true`; token counts may then be unavailable. A rejection of a second field can use the next repair. The profile doesn't change.
- **Malformed tool calls:** If the model names an unavailable tool, sends invalid arguments or signals a tool call without providing one, CodeNinja gives it a temporary correction specific to the problem. A new correction replaces the previous one. Discarded calls never execute.
- **Prompt policy errors:** See [below](#prompt-policy-errors).

Provider validation repairs apply to HTTP `400`/`422` and recognized stream errors before output. They don't apply after partial output, tool calls or a refusal, or for unknown errors, authentication failures or cancellation. A rejected request emits `usage` with `outcome: "error"` and no `assistant`. The next request has `purpose: "repair"`. The session diagnostics log records `cause: "unsupportedParameter"` or `"invalidPrompt"`. Corrections use fixed local instructions, never provider advice, and don't enter the transcript.

Separately, a server or overload error in the first stream event with no output or usage can use transport backoff, like a transient HTTP failure. Transport retries resend the same bytes and count as one provider attempt.

### Prompt policy errors

When Responses reports `invalid_prompt` and mentions “usage policy”, CodeNinja can add one temporary developer message asking for only permissible work and safe alternatives. If the provider supplies an error category it must be `invalid_request_error`. This covers HTTP validation errors, flat or nested `error` events and `response.failed`. A second policy rejection ends the request. Profiles that replace `input` via `extras` cannot receive the instruction and aren't retried for this error.

## Handoff

When context fills up in a trusted project, [automatic handoff](../README.md#automatic-handoff) continues in a new session within the same stream (`start` isn't repeated; the new session ID is in `handoff.to`).

A handoff emits the old session's final round (or a context-rejection `usage` with `outcome: "error"` and no `assistant`), the handoff-notes `usage` and `assistant`, `handoff`, and then the new session's events. Tool calls emitted during notes get `toolCall` and a `notExecuted` `toolResult`. Notes are skipped if the transcript is already too large; if the notes request overflows, it emits `usage` without `assistant`. When notes are missing, the handoff file falls back to the recorded task, latest user instructions, changes, command history, and a missing-notes explanation. Recovery continues from the handoff file without rerunning the original turn or duplicating completed tool events (which stay in the old session).

```
{"type":"toolResult","id":"call_7","outcome":"succeeded","result":"..."}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":851200,"cachedInputTokens":850000,"outputTokens":310,"reasoningTokens":null}
{"type":"assistant","text":"### Decisions\n...","reasoning":null}
{"type":"handoff","file":".agents/handoffs/20261005T130405Z-fix-login.md","from":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77","to":"019a04c1-2d8e-7f1b-8c3a-9e0d4f6a2b11"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"tool_calls","inputTokens":9100,"cachedInputTokens":5120,"outputTokens":52,"reasoningTokens":null}
```

After `context.maxHandoffs` handoffs (default `3`; `0` disables automatic handoff), `context.handoffPercent` stops triggering handoffs and the run stays in the current session; a subsequent length rejection ends with `error` and exit `1`. [Restricted projects](security.md) never hand off even if a threshold is set: a rejection ends with `error` and exit `1` without writing a handoff file.

## Goal

`-p "/goal <condition>"` runs a [goal](../README.md#goals) loop inside one stream (single `start`). One-shot `--resume` on a session with an active goal works the same way, and automatic handoffs carry the goal into the new session.

After each completed turn (including `Stop` continuations), a goal check runs without tools and emits `usage` followed by `goal` if it returns a verdict (failed, canceled, or verdict-less checks emit no `goal`):

- `notMet`: runs another turn (continuation prompt isn't streamed).
- `met`: ends with `result` (last turn's answer) and exit `0`.
- `impossible` or a pause (e.g. 3 consecutive turns with no tool call, a failed/canceled check, or no verdict): ends with `error` and exit `1`.

Example (`notMet`, follow-up turn, then `met`):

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
