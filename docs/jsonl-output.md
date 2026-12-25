# JSON Lines output for one-shot runs

`--output-format jsonl` makes a one-shot run (`--prompt`, or a prompt piped on stdin) write its events to stdout as
JSON Lines, so scripts and CI can follow tool calls, results, sub-agents and token use without reading the
human-readable stderr text. The default, `--output-format text`, prints only the final answer on stdout, exactly as
before.

```bash
codeninja -p "Read README.md and tell me its first heading" --output-format jsonl | jq -c .type
```

- The value is `text` or `jsonl`, in any letter case. Any other value prints
  `Unknown output format '<value>'; must be text or jsonl` to stderr and exits with code 2.
- `jsonl` needs a one-shot prompt. Without `--prompt` and without a prompt on stdin, one line on stderr says so and
  the run exits with code 2.
- Only stdout changes. stderr carries the same status, tool, warning and error lines as in text mode, and the session
  file and the diagnostics log keep their own formats. Exit codes are the same as in text mode: 0 for success, 1 for
  a provider or turn failure or a cancellation, 2 for a usage, config or prerequisite error. A tool call blocked by a
  hook or by the mode gate is not a failure. A [goal](#goal) run exits with 0 when the goal is achieved and 1 when it
  is impossible or pauses; `-p "/goal"` without a condition, or with a condition over 4,000 characters, exits with 2
  before anything is written.

## Line format

- Every line is one compact JSON object, UTF-8, ending in `\n`. Line breaks inside strings are escaped, so a line
  never spans two.
- Every object has a `type`. Field names are camelCase.
- Each line is written whole. Sub-agents and parallel tool calls run at the same time, so events from different calls
  can alternate, but two lines never mix.
- The stream is versioned on its own: `start` carries `schemaVersion`, now `1`. It is unrelated to the session file
  and the diagnostics log, which are JSON Lines too. Readers should skip event types and fields they do not know, and
  accept `outcome` values they do not know.

## Events

| `type` | Fields | Written |
|--------|--------|---------|
| `start` | `schemaVersion` (`1`), `sessionId`, `profile` (the profile's settings name), `mode` (`ask`, `plan` or `edit`) | Once, first. |
| `toolCall` | `id`, `name`, `input` (the arguments object the call ran with, after any `PreToolUse` hook's `updatedInput`; for a call that never ran, the arguments recorded for it, with any rejected non-JSON argument value represented deterministically as `{"$unsupportedType":"…"}` while preserving valid siblings), `agentId` for a child | When a call starts. A call that never started still gets one, just before its `toolResult`. |
| `toolResult` | `id`, `outcome` (`succeeded`, `failed`, `blockedByGate`, `blockedByHook`, `stoppedRepeated` or `notExecuted`), `result` (the text the model received), `agentId` for a child | When a call ends, on every path, and for a call that never ran when its round is saved. |
| `assistant` | `text` (possibly empty), `reasoning` (null when the response had no reasoning text) | Once per committed root model response. |
| `subagentStart` | `agentId`, `parentCallId` (the id of the parent's `Agent` call; `null` for a wake run), `description`, `profile` (the profile's settings name for a CodeNinja child and for a child on a [harness profile](../README.md#harness-profiles); the runner name, such as `claude` or `codex`, for an agent type's [external runner](../README.md#external-runners-claude-agy-codex-and-opencode)), and for a wake run `wokenBy` (the id of the [session chat](../README.md#session-chat) message that woke it) | When a child starts a run: its `Agent` run, or a wake run. |
| `subagentFinish` | `agentId`, `outcome` (`completed`, `canceled` or `failed`), `toolCalls` (the calls handed to a tool in that run; `notExecuted` calls are not counted) | When a child's run that started ends. |
| `usage` | `model`, `outcome` (`ok` or `error`), `finishReason`, `inputTokens`, `cachedInputTokens`, `outputTokens`, `reasoningTokens`, `agentId` for a child | Once per provider request, including failed requests and repair attempts. |
| `result` | `text` (the final answer text mode prints: the text of the last committed response; possibly empty) | Last, when the run succeeds. |
| `error` | `message`, `canceled` (`true` for a cancellation) | Last, when the run fails or is canceled. |
| `handoff` | `file` (the project-relative handoff file), `from` (the session the run leaves), `to` (the fresh session it continues in) | When the run hands off automatically (see [Automatic handoff](../README.md#automatic-handoff)), once both session files record the link and before any event of the fresh session. |
| `goal` | `verdict` (`met`, `notMet` or `impossible`), `reason` (the check's reason; possibly empty), `turns` (the turns checked since the goal was set, this one included) | Once per goal check that gives a verdict (see [`goal`](#goal)), after the checked turn's events and the check's `usage`. |
| `questionAsked` | `agentId` (the asking child's), `callId` (the id of its `RequestInput` call), `question` (the question as the child asked it) | When a sub-agent's [`RequestInput`](../README.md#asking-questions) call puts its question to a fork of main, before the call waits for its turn. |
| `questionResolved` | `agentId`, `callId`, `source` (`fork`, `default`, `none` or `canceled`), `answer` (the fork's answer for `fork`, the recommended option's text for `default`; `null` for `none` and `canceled`) | When that question is settled, on every path, before the call's `toolResult`. |

Field notes:

- `id` is the call id the model gave the call, so a `toolCall` and its `toolResult` share it.
- `outcome` of a `toolResult`: `failed` covers invalid arguments, a tool error, a timeout and a canceled call
  (`error: canceled`). `blockedByGate` means the mode gate refused the call. `blockedByHook` means a `PreToolUse` hook
  blocked it, or a `PostToolUse` hook blocked its result. `stoppedRepeated` means the model already made this exact call
  (same tool, same arguments) the profile's `loopLimit` times in a row, so it was not run; its `toolCall` comes just
  before its `toolResult`, and the run's exit code follows the usual rules. `notExecuted` means the call was never
  handed to a tool: a configured tool-call round limit (`tools.maxIterations`, unlimited by default) was reached,
  or the turn was canceled or failed before the call ran while other calls of the same response had already run.
  A call the model makes while a handoff asks it for its notes is never run either. Its `result` is `error: not executed`, as the transcript records it, and
  its `toolCall` comes just before it. At the round limit the last request is sent without tools, so a call in its
  response is unknown to it: after the repair attempts it is recorded, and streamed, as an `InvalidToolCall` call whose
  `input` names the tool the model asked for (`{"name": "Read", "raw": …}`). A turn canceled or failed before any
  call of its last response ran does not save that response, so those calls get no events. `result` is the whole text
  the model got: truncated to `tools.maxResultChars` with the spill-file note (a successful `Skill` activation and a
  successful `Read` with `full: true` are not cut; see
  [Tool output truncation](../README.md#tool-output-truncation)), followed by any syntax report and hook
  context, then, on a line of its own, the agent's unread [session chat](../README.md#session-chat) messages as a
  `<cn-context kind="chat">` block when it had any. That block also holds the sub-agents' resolved
  [question records](../README.md#asking-questions) the agent had not got, each one JSON object with its `question` and
  its `resolution` (`source`, `label`, `answer`), with one note line after the roster line, so the `result` of the
  root's `Agent` call shows the record of a question its child asked. That holds for every result a tool call returned, whatever its
  outcome; a `notExecuted` call's `result` is only `error: not executed`, and the messages stay unread for the agent's
  next result or message.
- `usage` fields are what the provider reported for that request. A count the provider did not report is `null`.
  `model` is the model id the request was sent with. `outcome` is `error` when the request failed. A request cut off by
  Ctrl+C writes no `usage`. A goal check's request writes a `usage` too, but no `assistant`. So does the fork request
  that answers a sub-agent's question: its `usage` carries the asking child's `agentId`, while its `model` is main's,
  since the request runs on main's profile.
- `questionAsked` and `questionResolved` belong to a child's `RequestInput` call: `agentId` is the child's full id and
  `callId` the call's `id`, as on its `toolCall` and `toolResult`. `source` says where the answer came from: `fork`, a
  fork of main answered on main's behalf; `default`, the fork wanted the user, who is never asked in a one-shot run, and
  recommended that option; `none`, there was no answer (no default, a reply without a verdict, or a failed fork
  request), so the child was told to decide itself; `canceled`, Ctrl+C canceled the call. The user answers only in a
  [question pane](../README.md#the-question-pane) of the interactive REPL, which writes no jsonl stream, so the source
  `operator` (the user's answer) never appears here. Nor do the question decision points run in a one-shot run: no pane
  is possible, so neither [`input.escalate`](jev.md#inputescalate) nor [`input.reply`](jev.md#inputreply) is consulted,
  and these events are the same with Jev on or off. These events came with sub-agent questions and left
  `schemaVersion` at `1`.
- `error.message` is the provider or turn error, `Turn canceled.` for a canceled turn, the hook's reason when a
  `UserPromptSubmit` hook blocks the prompt, or `Exited on Ctrl+C.` when Ctrl+C exits the run: a second Ctrl+C, or a
  first one while no turn is running to cancel (during a `UserPromptSubmit` hook, for example). For an automatic handoff
  it is `the run reached context.maxHandoffs (<N>) and cannot hand off again` after a too-long rejection once the run
  has reached `context.maxHandoffs`, the reason a handoff file or the session switch failed, or `Handoff canceled.`
  (with `canceled: true`) after a Ctrl+C while the handoff gathers the files changed or waits for the notes; then no
  file is written and no fresh session starts. A Ctrl+C at any other point of the handoff (writing the file, recording
  the baseline, switching sessions or running `SessionStart`) gives `Exited on Ctrl+C.`, possibly after the file or the
  fresh session already exists. The exit code is 1 either way. For a [goal](#goal) it is `goal impossible: <reason>`
  (`goal impossible` without a reason) when the check judges the goal impossible, or `goal paused: <why>` when the loop pauses after a check (`3 turns in a
  row made no tool call`, `the goal check was canceled` with `canceled: true`, `the goal check failed: <message>` or
  `the goal check gave no verdict`); a turn that fails or is canceled while a goal is set ends the stream with its usual
  message.

### Root and child events

Root events have no `agentId` key. Every `toolCall`, `toolResult` and `usage` of a sub-agent carries `agentId`, the
child's full session id (`<parentId>.<n>`), and so do `questionAsked`, `questionResolved` and the `usage` of the fork
request that answers its question. The stderr status lines name the child by its `<n>` alone (`Agent <n>:`),
so match them to the events by that suffix of `agentId`. That number is unique only within one session: after an
automatic handoff the fresh session's children count on above the highest `agent-<n>` its carried
[session chat](../README.md#session-chat) names as a sender (of a message or a question record) or a mention, and from 1 when it names none, not above
every child the old session had, so only `agentId` tells them apart. A child writes no
`assistant` event: its text and reasoning stay out of the stream, as they stay out of the terminal. Its answer reaches
the stream as the `result` of the parent's `Agent` call.

## Order and termination

- Nothing is written before `start`. `start` is written just before the `SessionStart` hooks run. A failure or a
  Ctrl+C before that point (usage, config, prerequisite or resume errors with exit 2, or a Ctrl+C while the session
  is set up) leaves stdout empty; anything after it ends the stream with `error`.
- After `start`, the run ends with exactly one `result` or `error`, and nothing follows it. This also holds when a
  `UserPromptSubmit` hook blocks the prompt, when the turn fails or is canceled, when Ctrl+C exits the run and when
  an unexpected exception ends the run.
- A Ctrl+C after `result`, while the run shuts down (MCP servers stopping, for example), writes nothing and exits with
  code 0, as text mode does after it printed the answer. A Ctrl+C after `error` writes nothing either and exits with
  code 1.
- A call's `toolCall` comes before its `toolResult`.
- A child's `RequestInput` call: its `toolCall`, then `questionAsked`, then the fork request's `usage` (none when Ctrl+C
  cuts it off), then `questionResolved`, then the call's `toolResult`, all with the child's `agentId`. Questions of
  several children are settled one fork request at a time, so a second child's `questionAsked` can come before the first
  one's `questionResolved`, and other children's events can come between them. A blank question gets neither event, and
  a root call, which the mode gate blocks, neither.
- The `notExecuted` calls of a response come after the events of its calls that ran, in the order the model made
  them; a child's come before its `subagentFinish`.
- A request's `usage` is written when its response has finished streaming, before the tool calls of that response
  run.
- A response's `assistant` comes after its `usage` and before the `toolCall` of its first call. A repair attempt
  that was rejected and retried writes a `usage` but no `assistant`.
- `result` carries the text of the last committed response. Usually that response's `assistant` comes just before
  it. When the provider's last response streams nothing after the tool results, no new `assistant` is written, and
  `result` repeats the text of the last response that was committed, the one whose calls just ran.
- For a sub-agent: the parent's `toolCall` for `Agent`, then `subagentStart`, the child's `usage`, `toolCall` and
  `toolResult` events, `subagentFinish`, and then the parent's `toolResult` for `Agent`. An external runner child,
  an agent type's runner or a harness profile's, has no `usage`, `toolCall` or `toolResult` events of its own; its
  `subagentFinish` counts the tool calls the CLI reported. An `Agent` call that fails before the child starts (an unknown type or an unusable profile, for example)
  writes no `subagentStart`. A one-shot run, the only kind with this stream, always runs claude children as `claude -p`,
  so its `toolCalls` for them are the calls the CLI's stream reported. [Interactive claude
  children](../README.md#interactive-claude-children) need the interactive REPL, which writes no such stream, so they
  add no event kind or field here; their status lines count each `PostToolUse` hook call instead.
- A CodeNinja child stays alive after its `Agent` call, and a mention in the session chat can wake it for another run.
  A wake run writes `subagentStart` with `parentCallId` `null` and `wokenBy`, then the child's `usage`, `toolCall` and
  `toolResult` events, then `subagentFinish`, and no parent `toolResult`: no parent call waits for it. It runs
  alongside anything else, so its events can come between the root's. The root is never woken in a one-shot run.
- `result` or `error` comes after every wake run's `subagentFinish`: the run waits for its children's wake runs before it
  ends. A Ctrl+C while it waits cancels them and ends the run with `error` (`Turn canceled.`, `canceled: true`).

Wake runs came with the session chat and left `schemaVersion` at `1`: they add events of the kinds above and one
optional field, and the stream's other rules are unchanged. A reader should know one thing: a wake run repeats
`subagentStart` and `subagentFinish` for an `agentId` it has seen already, with `parentCallId` `null` and `wokenBy`, so a
reader that pairs each `subagentStart` with the parent's `Agent` `toolCall` must accept `null` there and treat that
start as another run of the same child. A child woken by a root `ChatPost`, its wake run answering with `ChatPost` too:

```
{"type":"toolCall","id":"call_7","name":"ChatPost","input":{"text":"please check","mentions":["agent-1"]}}
{"type":"toolResult","id":"call_7","outcome":"succeeded","result":"posted message #1 as main; it is stored, not yet read."}
{"type":"subagentStart","agentId":"0199….1","parentCallId":null,"description":"inspect repository","profile":"fireworks/kimi-k3","wokenBy":1}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"tool_calls","inputTokens":4100,"cachedInputTokens":0,"outputTokens":30,"reasoningTokens":null,"agentId":"0199….1"}
{"type":"toolCall","id":"call_8","name":"ChatPost","input":{"text":"done checking","mentions":["main"]},"agentId":"0199….1"}
{"type":"toolResult","id":"call_8","outcome":"succeeded","result":"posted message #2 as agent-1; it is stored, not yet read.","agentId":"0199….1"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":4180,"cachedInputTokens":4100,"outputTokens":5,"reasoningTokens":null,"agentId":"0199….1"}
{"type":"subagentFinish","agentId":"0199….1","outcome":"completed","toolCalls":1}
```

A run where the model reads one file and then answers:

```
{"type":"start","schemaVersion":1,"sessionId":"0199…","profile":"fireworks/kimi-k3","mode":"ask"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"tool_calls","inputTokens":5120,"cachedInputTokens":0,"outputTokens":40,"reasoningTokens":null}
{"type":"assistant","text":"","reasoning":"I should read it."}
{"type":"toolCall","id":"call_1","name":"Read","input":{"file_path":"/work/README.md"}}
{"type":"toolResult","id":"call_1","outcome":"succeeded","result":"1\t# CodeNinja\n…"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":5300,"cachedInputTokens":5120,"outputTokens":12,"reasoningTokens":null}
{"type":"assistant","text":"The title is CodeNinja.","reasoning":null}
{"type":"result","text":"The title is CodeNinja."}
```

## Stop-hook continuations

A blocking `Stop` hook makes the run continue with another turn (see
[Hook input and output](../README.md#hook-input-and-output)). The stream has no event that marks it and no second
`start`: the continuation's `usage`, `assistant`, `toolCall` and `toolResult` events follow the stopped turn's
`assistant` like those of any root turn.

- The hook's reason is the continuation's user prompt, and user prompts are not events, so it appears on no stdout
  line.
- The run continues at most `hooks.maxStopContinuations` times (default `3`) for the prompt, and that count starts
  again for the turn that continues after each automatic handoff. When the cap is reached and the hook would block
  again, the run ends with `result` (the latest answer) and exit code 0 as usual; only the diagnostics log records
  `cap_reached`, so stdout does not show it.
- `result` carries the text of the last continuation's answer, not the text of the stopped turn.
- A continuation that fails or is canceled ends the stream with `error`, as any turn does. One that stops for a
  handoff or fails as too long hands off instead: a `handoff` event, then the fresh session's events, whose answer is
  the `result` (see [`handoff`](#handoff)).
- A blocking `SubagentStop` hook continues only that child: its continuation shows up as more `usage`, `toolCall`
  and `toolResult` events with the child's `agentId`, before its `subagentFinish`.

A run where the model reads one file, a `Stop` hook blocks once with `Count the lines too.`, and the model answers
the continuation:

```
{"type":"start","schemaVersion":1,"sessionId":"0199…","profile":"fireworks/kimi-k3","mode":"ask"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"tool_calls","inputTokens":5120,"cachedInputTokens":0,"outputTokens":40,"reasoningTokens":null}
{"type":"assistant","text":"","reasoning":"I should read it."}
{"type":"toolCall","id":"call_1","name":"Read","input":{"file_path":"/work/notes.txt"}}
{"type":"toolResult","id":"call_1","outcome":"succeeded","result":"1\tfirst line\n"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":5300,"cachedInputTokens":5120,"outputTokens":12,"reasoningTokens":null}
{"type":"assistant","text":"The first line is 'first line'.","reasoning":null}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":5340,"cachedInputTokens":5300,"outputTokens":8,"reasoningTokens":null}
{"type":"assistant","text":"It has one line.","reasoning":null}
{"type":"result","text":"It has one line."}
```

## `handoff`

A run whose context fills up continues in a fresh session (see [Automatic handoff](../README.md#automatic-handoff)).
The stream stays one stream with one `start`, so `sessionId` appears only there, and each later session is named by a
`handoff` event's `to`. The schema version stays `1`: readers that do not know `handoff` skip it.

Around a handoff, the stream has the old session's last round (its `usage`, `assistant`, `toolCall` and `toolResult`
events), then the notes request's `usage` and `assistant` (none when the notes were skipped; a call made in that
response adds its `toolCall` and `notExecuted` `toolResult`), then `handoff`, then the fresh session's events, whose
tool calls keep their `toolCall` and `toolResult` events:

```
{"type":"toolResult","id":"call_7","outcome":"succeeded","result":"…"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":851200,"cachedInputTokens":850000,"outputTokens":310,"reasoningTokens":null}
{"type":"assistant","text":"### Decisions\n…","reasoning":null}
{"type":"handoff","file":".agents/handoffs/20261005T130405Z-fix-login.md","from":"0199…","to":"019a…"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"tool_calls","inputTokens":9100,"cachedInputTokens":5120,"outputTokens":52,"reasoningTokens":null}
```

Once a run has reached `context.maxHandoffs`, the `context.handoffPercent` threshold no longer hands off and the run
continues in its current session. A turn the provider rejects as too long at that point ends the run with an `error`
event and exit code 1 instead of another `handoff`.

## `goal`

`-p "/goal <condition>"` runs a goal to its end (see [Goals](../README.md#goals)): its first turn's prompt is the
condition, and after each successful turn one goal check request judges the condition from the conversation. The stream
stays one stream with one `start`, and the schema version stays `1`: readers that do not know `goal` skip it.

- Each check writes its `usage` (the request is sent like any other, with `tool_choice: "none"`) and then one `goal`
  event, after the events of the turn it checked and of that turn's `Stop` continuations. A check that gives no verdict,
  fails or is canceled writes no `goal` event.
- `notMet` continues the run with another turn, whose events follow like those of any root turn; the continuation's
  prompt, like every user prompt, is on no stdout line.
- `met` ends the run with `result`, carrying the text of the last turn's answer, and exit code 0.
- `impossible` ends it with `error` (`goal impossible: <reason>`, or `goal impossible` without a reason), and a pause
  with `error` (`goal paused: <why>`), both with exit code 1.
- Runs without a goal write no `goal` event. A one-shot `--resume` of a session whose goal is still set runs the checks
  for its prompt too.
- An automatic handoff carries the goal: the `handoff` event, then the fresh session's events (its continue prompt
  carries the goal), and the checks go on there.

A run where the model reads a file, the first check finds the goal not met, and the second finds it met:

```
{"type":"start","schemaVersion":1,"sessionId":"0199…","profile":"fireworks/kimi-k3","mode":"ask"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"tool_calls","inputTokens":5120,"cachedInputTokens":0,"outputTokens":40,"reasoningTokens":null}
{"type":"assistant","text":"","reasoning":"I should read it."}
{"type":"toolCall","id":"call_1","name":"Read","input":{"file_path":"/work/notes.txt"}}
{"type":"toolResult","id":"call_1","outcome":"succeeded","result":"1\tfirst line\n"}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":5300,"cachedInputTokens":5120,"outputTokens":12,"reasoningTokens":null}
{"type":"assistant","text":"I read notes.txt.","reasoning":null}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":5420,"cachedInputTokens":5300,"outputTokens":30,"reasoningTokens":null}
{"type":"goal","verdict":"notMet","reason":"The answer does not give the line count.","turns":1}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":5460,"cachedInputTokens":5300,"outputTokens":8,"reasoningTokens":null}
{"type":"assistant","text":"notes.txt has one line.","reasoning":null}
{"type":"usage","model":"accounts/fireworks/models/kimi-k3","outcome":"ok","finishReason":"stop","inputTokens":5560,"cachedInputTokens":5460,"outputTokens":25,"reasoningTokens":null}
{"type":"goal","verdict":"met","reason":"The answer states that notes.txt has one line.","turns":2}
{"type":"result","text":"notes.txt has one line."}
```
