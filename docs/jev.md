# Jev decisions

Jev is an optional TypeSafe model that can handle [eight decisions](#decision-points) in CodeNinja, such as ranking search results, suggesting skills, and choosing sub-agent models. You can turn each decision on or off separately. If Jev times out, fails, or isn't confident enough, CodeNinja continues as it would without Jev.

> **Data sent to TypeSafe.** Jev is off by default. CodeNinja sends nothing to TypeSafe until you enable Jev in your [user settings](../README.md#settings) and supply an API key; exporting the key alone isn't enough.
>
> When enabled, CodeNinja sends context to `https://api.typesafe.ai`: prompts; search queries and matching snippets (with absolute paths for hits outside the project); skill names and descriptions; delegated tasks, agent types, and candidate profile metadata (never endpoints, keys, or sign-ins); tool names, inputs, and hook reasons; interactive `claude` and `agy` startup dialog screens on tmux or Herdr 1 (including workspace paths); sub-agent questions and options; and lines typed in the question pane with recent follow-ups. [Sensitive files](../README.md#sensitive-files) are stripped from search hits, and tool inputs targeting a sensitive `file_path` have all other top-level values withheld.

## Turning Jev on and off

Enable Jev in `settings.jsonc` (if present) or `settings.json` under `$XDG_CONFIG_HOME/codeninja` (default `~/.config/codeninja`):

```json
{
  "jev": {
    "enabled": true
  }
}
```

Then export `TYPESAFE_API_KEY`, or point `jev.apiKey` at another environment variable like `"${MY_JEV_KEY}"`. Prefer `${VAR}` over literal keys; the key goes only in the `Authorization` header and is never logged. Settings and environment variables load once per REPL or one-shot run, so changes apply on the next run.

To turn Jev off, remove `"enabled": true`, set `"jev": { "enabled": false }`, set `jev.apiKey` to `""`, or unset its environment variable (which has no effect on a literal key). You can also disable individual points in [Settings](#settings).

### Project settings can only turn Jev off

Project and project-local [settings files](../README.md#settings) can disable Jev or individual points (`"enabled": false`, `"apiKey": ""`) and tune `timeout`, `preview`, `model`, and thresholds. They cannot set `jev.enabled: true`, `enabled: true` on a point, or a non-empty `jev.apiKey`.

Restricted keys are ignored: CodeNinja logs a `settings-warning` entry and prints the file and key (never the value) to stderr. For `jev.enabled: true`, it also prints a one-time `hint:` line showing which user settings file to edit.

This restriction applies only to Jev. Project settings can still define providers (or override shipped ones) with custom endpoints and environment-variable keys, plus profiles that use them, so still review settings in untrusted repos.

## Settings

Configure Jev under `jev` in user, project, or project-local [settings files](../README.md#settings) (`.jsonc` replaces `.json` in each layer when present). Layers merge key by key from user to project to project-local after restricted project keys are stripped. `.claude/settings*.json` is for hooks only, no CLI flag sets a `jev` key, and unknown keys, wrong types, or out-of-range values fail validation.

| Key | Type | Default | Notes |
| --- | --- | --- | --- |
| `jev.enabled` | boolean | unset (off) | Must be `true` to turn Jev on. Project files: `false` only. |
| `jev.apiKey` | string | `${TYPESAFE_API_KEY}` | Expands `${VAR}` at startup; blank disables requests. Project files: `""` only. |
| `jev.model` | string | `jev-latest` | Blank uses `jev-latest`; ignored when `jev.preview` is `true`. |
| `jev.preview` | boolean | `false` | Uses `jev-preview` instead of `jev.model`. |
| `jev.timeout` | integer (s) | `2` | Positive integer, clamped to one day. |
| `jev.<point>.enabled` | boolean | `true` | Toggles one point while Jev is on. Project files: `false` only. |
| `jev.<point>.threshold` | number | `0.7` | Confidence threshold in `[0, 1]`; lower scores fall back (`low-confidence`). |

Valid `<point>` names: `search.rerank`, `subagent.route`, `skill.hint`, `hook.askBrake`, `claude.dialog`, `agy.dialog`, `input.escalate`, and `input.reply`.

Example user settings:

```json
{
  "jev": {
    "enabled": true,
    "timeout": 3,
    "preview": false,
    "model": "jev-latest",
    "apiKey": "${TYPESAFE_API_KEY}",
    "search": { "rerank": { "threshold": 0.6 } },
    "subagent": { "route": { "threshold": 0.8, "enabled": true } },
    "skill": { "hint": { "enabled": false } },
    "hook": { "askBrake": { "threshold": 0.9 } }
  }
}
```

## Requests

Each decision sends at most one `POST https://api.typesafe.ai/v1/systemone` request with `Authorization: Bearer <key>`. The endpoint is fixed (no custom endpoint or proxy setting), and failed requests are never retried.

- CodeNinja budgets 32,000 UTF-8 bytes for the state plus any one question, and 64,000 for the state plus all questions together. These conservative budgets approximate [Jev's default token limits](https://docs.typesafe.ai/models#context-length), not the HTTP body size. They count plain text before transport escaping, and compact JSON for structured state and questions. CodeNinja shortens the state to fit where possible. Each choice question can have up to 255 options.
- Decisions run inline, adding up to `jev.timeout` per check. A `Search` or `Agent` call running `hook.askBrake` before `search.rerank` or `subagent.route` can wait up to roughly twice `jev.timeout`.
- Auth and rate-limit errors pause requests across all points and sub-agents in the current process. The failing call logs `http-error`, and skipped calls fall back immediately with `backoff`:
  - `401` or `403`: stops requests until CodeNinja exits (the next run tries again).
  - `429` or `529`: pauses for `Retry-After` (or 30 seconds if missing), clamped between 1 second and 10 minutes.

## Decision points

### `search.rerank`

Runs on every `Search` call (root or child). Hits in [sensitive files](../README.md#sensitive-files) are dropped first; if none remain, it skips silently.

Jev sees the regex query and up to 255 deduplicated text and symbol hits in Grep order (`file:line` plus the matching line, with absolute paths outside the project). When Jev is confident, CodeNinja reorders hits before `head_limit` applies and prepends `no relevant hits` (after any withheld line) if none answer the query. On fallback, results stay in Grep order without that line. Hits and snippets are never written to the decision log.

### `subagent.route`

Picks a child profile for `Agent` calls with no explicit `model` (on the call or agent type) that aren't sent to an [external runner](../README.md#external-runners-claude-agy-codex-and-opencode) (via agent type `runner` or [`agents.runners`](../README.md#forcing-sub-agents-onto-a-runner)). Skips silently if fewer than two profiles are eligible.

Candidates come from your merged `profiles` (up to 255), excluding:

- providers in `agents.routing.deniedProviders`
- profiles with unresolved `${VAR}` values
- unavailable profiles (a `chatgpt` profile not signed in, or an external runner missing from `PATH`)
- external runners when forking or writing in edit mode
- non-`claude` external runners when the agent type sets `tools`

Jev sees the delegated task, agent type, parent profile name, `agents.routing.policy` (`economy`, `balanced` default, `quality-first`, or `latency-first`), and each candidate's name, type, provider, model, available [reasoning effort](../README.md#reasoning-effort) levels, cost class, and description (never endpoints, keys, sign-ins, `extras`, or sampling settings). On fallback, the child inherits the parent's profile, or fails if that provider is denied. Jev picks only the profile; reasoning effort still follows [Delegating to a sub-agent](../README.md#delegating-to-a-sub-agent), and an explicit effort the chosen profile doesn't support fails before launch.

### `skill.hint`

Runs on root user prompts (interactive, one-shot, or accepted plan) after `UserPromptSubmit` hooks allow them; skips slash commands, `Stop` continuations, child turns, and empty skill catalogs.

Jev sees your prompt and up to 255 skill names and descriptions. To fit the request limit, CodeNinja shortens descriptions first, then the prompt, accounting for JSON escaping. If the names leave no room for a prompt excerpt, CodeNinja skips the call rather than sending a partial catalog.

If a skill clearly fits, CodeNinja appends a `<cn-context kind="skill-hint">` note suggesting the model activate it with the `Skill` tool. Otherwise, or on fallback, nothing is added.

### `hook.askBrake`

Runs only when `PreToolUse` hooks merge to `ask` and `hooks.askDefault` (default `allow`) would let the call proceed. It never overrides a hook deny and never runs when no hook asks or `hooks.askDefault` is `deny`.

Jev sees the tool name, the first non-blank hook `ask` reason (if any), and the effective tool arguments (after `updatedInput`). If top-level `file_path` names a [sensitive file](../README.md#sensitive-files), all other top-level values become `[withheld: sensitive file]`. Non-object tool inputs are rejected rather than sent unredacted.

Jev checks four hazards:

- `dataLoss`: destroying, overwriting, or corrupting hard-to-recover data (excludes regenerated files like build outputs, dependency folders, caches, and logs).
- `secrets`: exposing credentials, keys, or tokens.
- `outsideProject`: modifying files, systems, or services outside the project (excludes routine dev work like installs, builds, tests, non-force pushes to non-shared branches, and opening PRs).
- `hardToUndo`: other hard-to-undo harm (same routine dev exclusions).

If Jev confidently flags a hazard, CodeNinja denies the call with a fixed message plus any hook reason:

```text
Jev judged this action risky: The action could leak secrets. Hook reason: Confirm deploy
```

Otherwise, or on fallback, the call proceeds.

### `claude.dialog`

On tmux or Herdr 1, Jev answers each distinct startup dialog in an [interactive `claude` child](../README.md#interactive-claude-and-agy-children) (`agents.claude.interactive`) pane before `SessionStart` (such as workspace trust, permissions warnings, or `.mcp.json` approval). Print-mode children and mid-run dialogs are never handled. Claude Code's 5-minute startup timeout includes time spent waiting on Jev or you.

Jev sees the dialog screen text, option labels, the child's task description, and its mode (`ask`, `plan`, or `edit`). When Jev is confident, CodeNinja selects the choice in the pane (Claude Code saves answers like folder trust so they don't return). On fallback, CodeNinja leaves the dialog for you and prints `Agent <n>: answer Claude Code's dialog in its pane`.

### `agy.dialog`

In an [interactive Agy pane](../README.md#interactive-claude-and-agy-children) on tmux or Herdr 1, Jev can answer the Antigravity CLI workspace trust prompt before the first `PreInvocation`. It sees the same inputs as `claude.dialog`. CodeNinja checks the dialog again before sending keys. Agy may remember the answer. Disable `jev.agy.dialog.enabled` to always make that choice yourself. Other prompts are yours to answer; the five-minute startup timeout includes the wait.

### Herdr Core and startup dialogs

When Claude Code or Antigravity CLI waits for a dialog in Herdr Core, CodeNinja points you to the child terminal. [Open that terminal and answer the dialog there](herdr-app.md#interactive-claude-and-agy). The panel's [**Needs you** card](herdr-app.md#answer-a-question) is for CodeNinja sub-agent `RequestInput` questions, not CLI trust or approval dialogs. `input.escalate` and `input.reply` can still work with a connected panel.

CodeNinja skips `claude.dialog` and `agy.dialog` on Core: queued keys could arrive after the dialog changes. Even when the notice mentions Jev, no dialog screen is sent to TypeSafe, no dialog keys are sent to the terminal, and no `kind: "jev"` record for that dialog is written to the child log.

For automatic startup dialog answers, use an interactive child on Herdr 1 or tmux. CodeNinja prefers Herdr 1, then Core, then tmux; setting `tmux.enabled: true` alone won't override Core. To use tmux inside Core, run CodeNinja in a real tmux session, set `tmux.enabled: true` and `herdr.panes: false`, keep the desired runner interactive, and restart CodeNinja. This turns off Herdr panes and automatic Chat, not Core status. Alternatively, `herdr.core: false` disables all Core integration, including the App panel and recovery; tmux is then available if enabled in a real tmux session and Herdr 1 isn't selected. Remember that trust choices can persist.

### `input.escalate`

When main's fork answers a sub-agent's [`RequestInput`](../README.md#asking-questions) with `ASK USER:` and a recommended `DEFAULT:` option, Jev decides whether to interrupt you. It runs only in an interactive REPL with a tmux or [Herdr 1](herdr.md) [question pane](../README.md#the-question-pane) or a connected [Herdr App panel](herdr-app.md), and remaining question budget (`agents.questions.maxPerWindow`); otherwise it skips.

Jev sees the sub-agent's task description and mode, the question, its options, and the recommended option. If Jev is confident you'd accept the default (for example, a safe, conventional, or easily reversible choice), CodeNinja uses it without opening a pane or spending a question slot. Otherwise, or on fallback, the pane opens as usual.

### `input.reply`

In a [question pane](../README.md#the-question-pane) or the connected [Herdr App panel](herdr-app.md#answer-a-question), choosing an option answers immediately and cancels any in-flight check. For any other non-blank reply, Jev decides whether you're answering or asking main a follow-up. When available, the pane footer or the **Needs you** card notes you can ask main. Ordinary Chat messages never answer a question.

Jev sees the question, its options, your trimmed line, and up to 10 prior follow-up exchanges in that pane. CodeNinja drops the oldest exchanges first to stay within the context budget. If the trimmed line exceeds 4,000 UTF-8 bytes or the state still won't fit, it falls back without sending a request.

Answers resolve the question right away. Follow-ups go to main's fork (plain text, no tools), printing `main: ...` in the pane while keeping the question open and resetting its timeout. On fallback, your line is treated as your answer.

## Fallbacks

Jev failures never abort your session. Only `Ctrl+C` propagates: it logs `canceled` and cancels the surrounding operation as usual.

Checked in order; the first match sets `fallbackReason`:

| `fallbackReason` | Meaning |
| --- | --- |
| `canceled` | Canceled with `Ctrl+C` before or during the request; propagates instead of falling back. |
| `disabled` | `jev.enabled` isn't `true`, or `jev.<point>.enabled` is `false`. No key is read when Jev is off. |
| `no-key` | Enabled, but `jev.apiKey` is blank or points to an unset or empty variable. |
| `filter-error` | Failed to build the request payload. |
| `invalid-request` | Exceeded a limit (for example, more than 255 choices) or couldn't fit the required state. |
| `backoff` | Paused after an earlier `401`/`403` or `429`/`529`. |
| `timeout` | No response within `jev.timeout`. |
| `http-error` | Non-2xx HTTP status or network error. |
| `invalid-response` | Malformed or incomplete answer, unlisted option, or probability or confidence outside `[0, 1]`. |
| `interpret-error` | Failed to interpret Jev's answer. |
| `no-interpretation` | Valid JSON, but unusable (for example, missing confidence). |
| `low-confidence` | Confidence fell below `jev.<point>.threshold`. |

## Decision log

Each decision writes a `kind: "jev"` JSON line to `<sessionId>.log.jsonl` in your project's folder under `$XDG_STATE_HOME/codeninja/sessions/` (default `~/.local/state/codeninja/sessions/`). Child decisions (`search.rerank`, `hook.askBrake`, `claude.dialog`, `agy.dialog`, `input.escalate`, `input.reply`) go to `<parentId>.<n>.log.jsonl`; `subagent.route` goes to the parent's log. Skipped points log nothing, while `disabled` and `no-key` still log a line.

To list a session's decisions:

```bash
jq -c 'select(.kind == "jev")' <sessionId>.log.jsonl
```

Each `jev` line includes `ts`, `session`, `kind` (`"jev"`), and:

| Field | Meaning |
| --- | --- |
| `point` | Decision point name. |
| `model` | Model ID returned by Jev, or `null` if no valid response was parsed. |
| `answers` | Raw `answers` object from Jev, or `null`. |
| `confidence` | Confidence score for applied answers and `low-confidence` fallbacks; otherwise `null`. |
| `chosen` | Value used (Jev's answer or the fallback; `null` on `canceled`). |
| `fallbackUsed` | `false` if Jev's answer was applied, `true` on fallback. |
| `fallbackReason` | Reason from [Fallbacks](#fallbacks), or `null` when applied. |

Example applied decision:

```json
{"ts":"2026-10-02T09:14:03.5120000Z","session":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77","kind":"jev","point":"hook.askBrake","model":"jev-1","answers":{"dataLoss":{"type":"noul","noul":0.12},"secrets":{"type":"noul","noul":0.93},"outsideProject":{"type":"noul","noul":0.41},"hardToUndo":{"type":"noul","noul":0.2}},"confidence":0.93,"chosen":"secrets","fallbackUsed":false,"fallbackReason":null}
```

Restricted Jev keys in project settings write a `settings-warning` line at startup naming the file and key (never the value):

```json
{"ts":"2026-10-02T09:14:01.2210000Z","session":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77","kind":"settings-warning","file":"/repo/.codeninja/settings.json","key":"jev.enabled","reason":"user-settings-only"}
```
