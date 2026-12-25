# Jev decisions

Jev is an optional model from TypeSafe. It can rank search results, suggest skills and choose a model for a sub-agent. You can enable or disable each of its [seven decisions](#decision-points) separately. If Jev times out, fails or isn't confident enough, CodeNinja proceeds as it would without Jev.

> **Data sent to TypeSafe.** Jev is off by default. CodeNinja makes no Jev requests until you enable it in your [user settings](../README.md#settings) and supply a key. Exporting the key alone isn't enough.
>
> When enabled, CodeNinja sends prompt-derived context to `https://api.typesafe.ai`: your prompts, search queries and matching snippets (including absolute paths for hits outside the project), skill names and descriptions, delegated tasks and agent types, candidate profile metadata (never endpoints, keys, or sign-ins), tool names, tool inputs, and hook reasons, interactive `claude` startup screens, sub-agent questions and options, and lines typed in the question pane with recent follow-ups. [Sensitive files](../README.md#sensitive-files) are stripped from search hits, and tool inputs targeting a sensitive `file_path` have all other top-level values withheld.

## Turning Jev on and off

Add the opt-in to `settings.jsonc` (if present) or `settings.json` in `$XDG_CONFIG_HOME/codeninja` (default `~/.config/codeninja`):

```json
{
  "jev": {
    "enabled": true
  }
}
```

Then export `TYPESAFE_API_KEY` in your shell, or point `jev.apiKey` at another environment variable such as `"${MY_JEV_KEY}"` in your user settings. Prefer `${VAR}` references over literal keys; CodeNinja sends the key only in the `Authorization` header and never writes it to logs. Settings and environment variables are read once at startup (each REPL or one-shot run), so changes apply on the next run.

To turn Jev off, remove `"enabled": true`, set `"jev": { "enabled": false }`, clear `jev.apiKey` (`""`), or unset the referenced environment variable (which has no effect on a literal key). You can also disable individual points without turning Jev off globally, as shown in [Settings](#settings).

### Project settings can only turn Jev off

Project and project-local [settings files](../README.md#settings) can disable Jev or individual points (`"enabled": false` or `"apiKey": ""`) and tune `timeout`, `preview`, `model`, and thresholds. They can never set `jev.enabled: true`, `enabled: true` on a decision point, or a non-empty `jev.apiKey`.

If a project file sets any of those restricted keys, CodeNinja ignores them, logs a `settings-warning` entry, and prints a warning to stderr naming the file and key (never the value). When the ignored key is `jev.enabled: true`, it also prints a one-time `hint:` line showing which user settings file to edit if you want to opt in.

This guardrail covers Jev only. Project settings can still define providers (including overriding shipped ones) with custom endpoints and environment-variable keys, plus profiles that use them, so still review settings in untrusted repos.

## Settings

Configure Jev under `jev` in user, project, or project-local [settings files](../README.md#settings). Within each layer, `.jsonc` replaces `.json` when present. `.claude/settings*.json` files configure hooks only, and no CLI flag sets a `jev` key. Layers merge key by key from user to project to project-local after restricted project keys are stripped. Unknown keys, wrong types, or out-of-range values fail settings validation.

| Key | Type | Default | Notes |
| --- | --- | --- | --- |
| `jev.enabled` | boolean | unset (off) | Must be `true` to enable Jev. Project files may only set `false`. |
| `jev.apiKey` | string | `${TYPESAFE_API_KEY}` | `${VAR}` expands from the environment at startup; blank disables requests. Project files may only set `""`. |
| `jev.model` | string | `jev-latest` | Model name (blank uses `jev-latest`). Ignored when `jev.preview` is `true`. |
| `jev.preview` | boolean | `false` | Uses `jev-preview` instead of `jev.model`. |
| `jev.timeout` | integer (s) | `2` | Positive integer; clamped to one day. |
| `jev.<point>.enabled` | boolean | `true` | Turns one point on or off while Jev is enabled. Project files may only set `false`. |
| `jev.<point>.threshold` | number | `0.7` | Confidence threshold in `[0, 1]`; lower scores fall back (`low-confidence`). |

Valid `<point>` names are `search.rerank`, `subagent.route`, `skill.hint`, `hook.askBrake`, `claude.dialog`, `input.escalate`, and `input.reply`.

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

Each decision makes at most one `POST https://api.typesafe.ai/v1/systemone` request with `Authorization: Bearer <key>`. The endpoint is fixed (no custom endpoint or proxy setting), and CodeNinja never retries failed requests.

- Requests are capped at 32,000 UTF-8 bytes (fields are truncated to fit) and 255 choices per question.
- Decisions run inline, adding up to `jev.timeout` to the step waiting on them. A `Search` or `Agent` call that runs `hook.askBrake` and then `search.rerank` or `subagent.route` can wait up to roughly twice `jev.timeout`.
- Auth and rate-limit errors pause requests across all points and sub-agents in the current process. CodeNinja never waits or retries: the failing call logs `http-error`, and skipped decisions fall back immediately with `backoff`:
  - `401` or `403`: stops requests until CodeNinja exits (the next run tries again).
  - `429` or `529`: pauses for the `Retry-After` header duration, or 30 seconds if missing, clamped between 1 second and 10 minutes.

## Decision points

### `search.rerank`

Every `Search` call (root or child) with at least one hit outside [sensitive files](../README.md#sensitive-files) asks Jev to rank the matches. Calls with no non-sensitive hits skip silently.

Sensitive-file hits are dropped before anything is built. Jev sees the regex query and up to 255 deduplicated text and symbol hits in Grep order (`file:line`, with absolute paths for hits outside the project, plus the matching line). If Jev is confident, hits are reordered before `head_limit` applies, and a `no relevant hits` line is prepended (after any withheld line) when Jev judges that none of the hits answer the query. On fallback, results stay in Grep order without that line. Hits and snippets are never written to the decision log.

### `subagent.route`

When an `Agent` call has no explicit `model` on the call or agent type, and is not sent to an [external runner](../README.md#external-runners-claude-agy-codex-and-opencode) (via agent type `runner` or [`agents.runners`](../README.md#forcing-sub-agents-onto-a-runner)), Jev can pick the child's profile. If fewer than two profiles are eligible, this point skips silently.

Eligible candidates come from your merged `profiles` (up to 255), excluding providers listed in `agents.routing.deniedProviders`, profiles with unresolved `${VAR}` values, unavailable profiles (an unsigned-in `chatgpt` profile or an external runner missing from `PATH`), external runner profiles when forking or writing in edit mode, and non-`claude` external runner profiles when the agent type sets `tools`.

Jev receives the delegated task, agent type, parent profile name, `agents.routing.policy` (`economy`, `balanced` default, `quality-first`, or `latency-first`), and each candidate's name, type, provider, model, available [reasoning effort](../README.md#reasoning-effort) levels, cost class, and description (never endpoints, keys, sign-ins, `extras`, or sampling settings). On fallback, the child inherits the parent's profile, or fails if that provider is denied. Jev picks only the profile; reasoning effort still follows [Delegating to a sub-agent](../README.md#delegating-to-a-sub-agent), and an explicit effort that the chosen profile lacks fails before launch.

### `skill.hint`

After `UserPromptSubmit` hooks allow a root user prompt (interactive, one-shot, or accepted plan), Jev checks whether any loaded skill fits the request. Slash commands, `Stop` continuations, child turns, and empty skill catalogs skip it.

The request includes your prompt and up to 255 skill names and descriptions. When a skill clearly applies, CodeNinja appends a `<cn-context kind="skill-hint">` note suggesting the model activate it with the `Skill` tool. Otherwise, or on fallback, nothing is added.

### `hook.askBrake`

If `PreToolUse` hooks merge to `ask` and `hooks.askDefault` (default `allow`) would let the call proceed, Jev checks whether the action is risky. It never runs when no hook asks, when a hook already denies, or when `hooks.askDefault` is `deny`. It only blocks calls that hooks allowed; an existing hook deny always wins.

CodeNinja sends the tool name, the first non-blank hook `ask` reason (if any), and the effective tool arguments (after `updatedInput`). If top-level `file_path` names a [sensitive file](../README.md#sensitive-files), every other top-level value is replaced with `[withheld: sensitive file]`. Non-object tool inputs are rejected rather than sent unredacted.

Jev checks four hazards:

- `dataLoss`: destroying, overwriting, or corrupting hard-to-recover data (excludes regenerated files such as build outputs, dependency folders, caches, and logs).
- `secrets`: exposing credentials, keys, or tokens.
- `outsideProject`: modifying files, systems, or services outside the project (excludes routine dev work like installs, builds, tests, non-force pushes to non-shared branches, and opening PRs).
- `hardToUndo`: other harm that is hard to undo (same routine dev exclusions).

When Jev is confident in a hazard, CodeNinja denies the call with a fixed message plus any hook reason:

```text
Jev judged this action risky: The action could leak secrets. Hook reason: Confirm deploy
```

When Jev finds no hazard, or on fallback, the allow stands.

### `claude.dialog`

While an [interactive `claude` child](../README.md#interactive-claude-children) (`agents.claude.interactive`) starts up before `SessionStart`, Jev can answer each distinct startup dialog shown in its pane (such as workspace trust, permissions warnings, or `.mcp.json` approval). Print-mode children and dialogs that appear mid-run are never handled by Jev. Claude Code's 5-minute startup timeout includes any time spent waiting on Jev or on you.

Each request carries the dialog screen text, its option labels, the child's task description, and its mode (`ask`, `plan`, or `edit`). A confident choice is typed into the pane with arrow keys and `Enter` (Claude Code saves answers like folder trust so those dialogs do not return). On fallback, CodeNinja sends no keys, leaves the dialog for you in the pane, and prints `Agent <n>: answer Claude Code's dialog in its pane`.

### `input.escalate`

When main's fork responds to a sub-agent's [`RequestInput`](../README.md#asking-questions) with `ASK USER:` and a recommended `DEFAULT:` option, Jev can decide whether you actually need to be interrupted. This only runs in an interactive REPL with tmux [question panes](../README.md#the-question-pane) and remaining question budget (`agents.questions.maxPerWindow`); one-shot runs, non-tmux sessions, questions without a default, and exhausted budgets skip it.

CodeNinja sends the sub-agent's task description and mode, the question, its options, and the recommended option. If Jev is confident you would accept the default (for instance, a safe, conventional, or easily reversible choice), CodeNinja replies with that default without opening a pane or spending a question slot. Otherwise, or on fallback, the pane opens as usual.

### `input.reply`

In a [question pane](../README.md#the-question-pane), typing an option number answers immediately and cancels any in-flight check. For any other non-blank line you type, Jev decides whether you are answering the question or asking main a follow-up. While this point is active and not backed off, the pane footer notes that you can ask main about the question.

For each check, CodeNinja sends the question, its options, your typed line, and up to 10 earlier follow-up exchanges in that pane. Answers resolve the question right away. Follow-ups go to main's fork (plain text, no tools), whose reply prints in the pane (`main: ...`) while the question stays open and its timeout resets. On fallback, your line is treated as your answer.

## Fallbacks

Jev failures never abort your session. The only exception is `Ctrl+C`, which logs `canceled` and cancels the surrounding operation as usual.

Checks run in order; the first match sets `fallbackReason`:

| `fallbackReason` | Meaning |
| --- | --- |
| `canceled` | Canceled before or during the request (`Ctrl+C`); cancellation propagates instead of falling back. |
| `disabled` | `jev.enabled` is not `true`, or `jev.<point>.enabled` is `false`. No request is sent and no key is read when Jev is off. |
| `no-key` | Enabled, but `jev.apiKey` is blank or points to an unset/empty variable. |
| `filter-error` | Failed to build the request payload from the input. |
| `invalid-request` | Request still exceeded Jev's limits after truncation (for example, more than 255 choices). |
| `backoff` | Requests are paused after an earlier `401`/`403` or `429`/`529` response. |
| `timeout` | No response within `jev.timeout`. |
| `http-error` | Non-2xx HTTP status or network failure. |
| `invalid-response` | Response was malformed, incomplete, or picked an unlisted option. |
| `interpret-error` | Failed to interpret Jev's answer for this point. |
| `no-interpretation` | Answer was valid JSON but unusable (for example, missing confidence). |
| `low-confidence` | Confidence was below `jev.<point>.threshold`. |

## Decision log

Each decision writes one `kind: "jev"` JSON line to `<sessionFolder>/<sessionId>.log.jsonl`.

`<sessionFolder>` is `<$XDG_STATE_HOME or ~/.local/state>/codeninja/sessions/<sanitized project root>-<hash12>`, where `<sanitized project root>` replaces every character outside ASCII letters and digits in the absolute project path with `-`, and `<hash12>` is the first 12 hex characters of the path's SHA-256 hash. CodeNinja falls back to `~/.local/state` when `XDG_STATE_HOME` is unset, blank, or relative.

Child decisions (`search.rerank`, `hook.askBrake`, `claude.dialog`, `input.escalate`, and `input.reply`) go to the child's log (`<parentId>.<n>.log.jsonl`); `subagent.route` goes to the parent's log. Points skipped by their own conditions write nothing, while `disabled` and `no-key` decisions still write a line.

To list a session's decisions:

```bash
jq -c 'select(.kind == "jev")' <sessionId>.log.jsonl
```

Each `jev` line includes `ts`, `session`, `kind` (`"jev"`), and:

| Field | Meaning |
| --- | --- |
| `point` | Decision point name. |
| `model` | Model id returned by Jev, or `null` if no valid response was parsed. |
| `answers` | Raw `answers` object from Jev, or `null`. |
| `confidence` | Confidence score for applied answers and `low-confidence` fallbacks; otherwise `null`. |
| `chosen` | Value CodeNinja used (Jev's answer or the fallback; `null` on `canceled`). |
| `fallbackUsed` | `false` when Jev's answer was applied, `true` on fallback. |
| `fallbackReason` | Reason from [Fallbacks](#fallbacks), or `null` when Jev's answer was applied. |

Example of an applied decision:

```json
{"ts":"2026-10-02T09:14:03.5120000Z","session":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77","kind":"jev","point":"hook.askBrake","model":"jev-1","answers":{"dataLoss":{"type":"noul","noul":0.12},"secrets":{"type":"noul","noul":0.93},"outsideProject":{"type":"noul","noul":0.41},"hardToUndo":{"type":"noul","noul":0.2}},"confidence":0.93,"chosen":"secrets","fallbackUsed":false,"fallbackReason":null}
```

When a project settings file sets a restricted Jev key, startup also writes one `settings-warning` line naming the file and key (never the value):

```json
{"ts":"2026-10-02T09:14:01.2210000Z","session":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77","kind":"settings-warning","file":"/repo/.codeninja/settings.json","key":"jev.enabled","reason":"user-settings-only"}
```
