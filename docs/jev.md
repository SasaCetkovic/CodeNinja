# Jev decisions

> **Data sent to TypeSafe.** Jev is off by default. It runs only after you turn it on with `"jev": { "enabled": true }` in your user settings file (`$XDG_CONFIG_HOME/codeninja/settings.json`, default `~/.config/codeninja/settings.json`) and a key is available (by default a nonblank `TYPESAFE_API_KEY`). An exported key alone sends nothing, and project settings cannot turn Jev on or supply its key. While it is on, CodeNinja sends prompt-derived data to `https://api.typesafe.ai`: your prompts, search snippets (query, file paths, including absolute paths for hits outside the project, line numbers and line text; never from [sensitive files](../README.md#sensitive-files)), skill names and descriptions, delegated task text, agent type names, the parent profile name and every candidate profile's name and model id, tool names, tool inputs (for example shell commands and file contents a tool would write; for an input whose `file_path` is a sensitive file, only that path) and the free-text reasons hooks give. To turn it off again, remove the opt-in or set `jev.enabled: false`, or set `enabled: false` on individual decision points; a project can also turn Jev or a point off for itself. See [Turning Jev on and off](#turning-jev-on-and-off).

Jev is the TypeSafe System One model. CodeNinja asks it four small questions at fixed decision points: how to order search hits, which profile and effort a delegated child should use, whether a skill fits the user's prompt, and whether a tool call a hook wanted confirmed is risky. Each decision is fail-open: when Jev is off, slow, failing or not confident enough, CodeNinja does exactly what it would do without Jev.

## Turning Jev on and off

Jev is off until you turn it on in your user settings file, `$XDG_CONFIG_HOME/codeninja/settings.json` (default `~/.config/codeninja/settings.json`):

```json
{
  "jev": {
    "enabled": true
  }
}
```

While `jev.enabled` is unset or `false`, CodeNinja reads no key and creates no Jev client, even with `TYPESAFE_API_KEY` exported: no request is ever sent, and every decision point falls back with reason `disabled`. Jev is enabled only when the merged value is exactly `true`.

Once it is on, Jev also needs a key. `jev.apiKey` defaults to `${TYPESAFE_API_KEY}`. `${VAR}` references expand from the CodeNinja process environment at startup (each REPL or one-shot run). When the variable is unset or empty, or the key is blank, CodeNinja creates no Jev client: no request is ever sent, and every decision for an enabled point falls back with reason `no-key`. Your user settings can name another variable:

```json
{
  "jev": {
    "enabled": true,
    "apiKey": "${MY_JEV_KEY}"
  }
}
```

### Project settings can only turn Jev off

A project's `.codeninja/settings.json` and `.codeninja/settings.local.json` can switch Jev off for that project, but never on. They may set:

- `"jev": { "enabled": false }`: Jev is off for the project, and every point falls back with `disabled`.
- `enabled: false` on a decision point: that point is off and falls back with `disabled`.
- `"jev": { "apiKey": "" }`: the opt-out from earlier versions; there is no client, and every enabled point falls back with `no-key`.
- `timeout`, `preview`, `model` and point thresholds, as before.

They cannot set `jev.enabled: true`, `enabled: true` on a decision point, or a non-empty `jev.apiKey` (a `${VAR}` reference, a literal key or whitespace only). Only your user settings and the built-in defaults can turn Jev or a point on or choose the key, so a cloned repository cannot start sending its data to TypeSafe or redirect the key to another environment variable. This rule covers only Jev: project profiles can still choose a provider endpoint and reference any environment variable as their key, so review the profiles of untrusted repositories. Each such key is ignored, loading continues, and CodeNinja prints one warning per ignored key on stderr naming the file and the key, never the key's value. When the ignored key is `jev.enabled: true`, the project is taken to recommend Jev, and one `hint:` line follows that tells you where to turn it on. For a project file that sets both keys:

```text
warning: ignoring 'jev.enabled' in '/repo/.codeninja/settings.json': only user settings can turn Jev on
hint: this project recommends Jev; to turn it on, set "jev": { "enabled": true } in /home/u/.config/codeninja/settings.json
warning: ignoring 'jev.apiKey' in '/repo/.codeninja/settings.json': only user settings can set the Jev key
```

A decision point's `enabled: true` gets `only user settings can turn a Jev decision point on`. Warnings come in a fixed order: `.codeninja/settings.json` before `.codeninja/settings.local.json`, and within a file `jev.enabled`, `jev.apiKey`, then `search.rerank`, `subagent.route`, `skill.hint` and `hook.askBrake`. The hint prints once per startup, even when both project files set `jev.enabled: true`. The warnings appear at every startup, including one-shot runs and `--resume`, and each ignored key is also written to the session's diagnostics log as a `settings-warning` line (see [Decision log](#decision-log)). They go only to stderr and the diagnostics log, never to the model. The file paths in these lines have line endings replaced with a space and control and Unicode format characters replaced with `_`, as in settings errors.

### Turning Jev off

- Remove `"enabled": true` from your user settings, or set `"jev": { "enabled": false }`. Every point then falls back with `disabled`.
- Set `enabled: false` on a decision point. That point sends nothing and falls back with `disabled`, even when no key is configured; the other points are unaffected.
- Set `"jev": { "apiKey": "" }`, or unset `TYPESAFE_API_KEY` (or the variable `jev.apiKey` names) before starting CodeNinja. Every enabled point then falls back with `no-key`. Unsetting a variable does not affect a literal key in your user settings.

A project can use the settings above to turn Jev or a point off for itself, and no project layer can undo your opt-out, because a project `true` is ignored.

```json
{
  "jev": {
    "skill": { "hint": { "enabled": false } },
    "hook": { "askBrake": { "enabled": false } }
  }
}
```

Settings and the environment are read once at startup (each REPL or one-shot run); changes take effect in the next run. The key is sent only in the request's `Authorization` header and is never written to session logs or diagnostics. Prefer a `${VAR}` reference over a literal key in settings files.

## Settings

Jev settings live under `jev` in `$XDG_CONFIG_HOME/codeninja/settings.json` (default `~/.config/codeninja/settings.json`), the project's `.codeninja/settings.json` or `.codeninja/settings.local.json`. `.claude/settings*.json` files contribute hooks only and cannot configure Jev. `jev.enabled: true`, a point's `enabled: true` and a non-empty `jev.apiKey` take effect only in the user file; the project files can only turn things off (see [Project settings can only turn Jev off](#project-settings-can-only-turn-jev-off)).

| Key | Type | Default | Validation |
| --- | --- | --- | --- |
| `jev.enabled` | boolean | unset (off) | Boolean. `true` enables Jev; unset or `false` means off and every point falls back with `disabled`. A project file can set only `false`. |
| `jev.timeout` | integer (seconds) | `2` | Positive integer. Values above one day are clamped to one day. |
| `jev.preview` | boolean | `false` | Boolean. `true` uses `jev-preview` and ignores `jev.model`. |
| `jev.model` | string | `jev-latest` | String. A blank value uses `jev-latest`. |
| `jev.apiKey` | string | `${TYPESAFE_API_KEY}` | String. `${VAR}` references expand from the environment; blank means no client. A project file can set only `""`. |
| `jev.search.rerank.threshold` | number | `0.7` | Number in [0, 1]. |
| `jev.search.rerank.enabled` | boolean | `true` | Boolean. |
| `jev.subagent.route.threshold` | number | `0.7` | Number in [0, 1]. |
| `jev.subagent.route.enabled` | boolean | `true` | Boolean. |
| `jev.skill.hint.threshold` | number | `0.7` | Number in [0, 1]. |
| `jev.skill.hint.enabled` | boolean | `true` | Boolean. |
| `jev.hook.askBrake.threshold` | number | `0.7` | Number in [0, 1]. |
| `jev.hook.askBrake.enabled` | boolean | `true` | Boolean. |

An unset point `enabled` means `true` once `jev.enabled` is `true`; a project file can set it only to `false`. `threshold` is the minimum confidence Jev's answer needs to be used; an answer with confidence at or above it is used, anything lower falls back with `low-confidence`. An unknown key under `jev`, a wrong value type or an out-of-range value is a settings error naming the file and key.

A complete example for the user settings file:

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

`jev` is set only in settings files; no command-line flag sets a `jev` key. Settings layers merge from user to project to project local, key by key: a higher layer overrides only the keys it sets, down to an individual point's `threshold` or `enabled`. For example, a user file that sets `jev.timeout` and a project file that sets only `jev.skill.hint.enabled: false` together give both. An empty string is a value, so `"apiKey": ""` in a project file overrides the user's key. The exception is the keys only user settings may set: a project file's `jev.enabled: true`, point `enabled: true` and non-empty `jev.apiKey` are removed before the merge, so the user's value (or the default) stays.

## Requests

Each decision makes at most one `POST https://api.typesafe.ai/v1/systemone` request with `Authorization: Bearer <key>` and a JSON body `{model, state, questions}`. `model` is the resolved model, `state` is the point's filtered state text described below, and `questions` holds the point's one or two questions. The endpoint is fixed: there is no endpoint or proxy setting. There are no retries. The request runs under `jev.timeout`; the point falls back when it expires.

The state plus the longest question must fit in 32,000 UTF-8 bytes. Each point first shortens its own fields (snippets, descriptions, task text, tool input strings) to fit; as a last resort the state is cut and ends with `…[truncated]`. A choice question has at most 255 options.

Decisions run inline, so a slow Jev adds up to `jev.timeout` to the step that waits on it: a Search call, an `Agent` call, the start of a turn, or a tool call a hook asked about. The timeout applies per decision: a `Search` or `Agent` call that first passes `hook.askBrake` can then wait for `search.rerank` or `subagent.route`, adding up to roughly twice `jev.timeout`.

## Decision points

### `search.rerank`

**When it runs:** on every `Search` tool call, in the root session and in children, that finds at least one hit outside the sensitive files. With no such hits it makes no request and logs nothing. The shortlist is the deduplicated text and symbol hits in Grep order (file path by ordinal comparison, then line number), at most 255; when a text hit and a symbol hit share a file and line, the text hit is kept.

**What it sends:** hits in [sensitive files](../README.md#sensitive-files) (the built-in denylist plus `search.sensitiveFiles`) are dropped before the shortlist is capped, so no path, line or snippet from a withheld file is ever sent; the tool result only counts them. Jev gets the search query and every shortlisted hit as `id` (`h1`, `h2`, … in Grep order), `at` (the project-relative `file:line`, or the absolute path for a file outside the project) and `text` (the matching line, whitespace collapsed, up to 200 UTF-16 code units plus `…` when truncated, with the cap halved further when needed to fit the request). Jev picks the best hit and judges whether any hit answers the query.

**Confident effect:** the hits are reordered with Jev's pick first and the rest by Jev's probabilities (ties keep Grep order). When Jev judges that no hit answers the query, the result is still reordered and starts with a `no relevant hits` line (after the withheld line, when there is one). `head_limit` applies after reordering.

**Fallback:** Grep order with no `no relevant hits` line, exactly as without Jev.

**Confidence:** when Jev judges no hit relevant (probability `p` below 0.5) the confidence is `1 - p`; otherwise it is the lower of the pick's confidence and `p`.

**`chosen`:** `{"order": ["h2", "h1", …], "noRelevantHits": false}`. The fallback logs the Grep order. Hits and snippets are never logged.

### `subagent.route`

**When it runs:** on an `Agent` call when neither the call's `model` nor the agent type's `model` fixes the child profile. The parent decides it before the child exists, so it is logged in the parent session log. It makes no request and logs nothing when there are no resolvable configured profiles, or only one and that profile has no default `reasoningEffort` (nothing to choose). Candidates are the configured profiles in settings order, skipping aliases, profiles that do not resolve (for example an unset API-key variable) and profiles with `provider.auth: "chatgpt"` when there is no ChatGPT sign-in to try, at most 255.

**What it sends:** `task` (the delegated task prompt, whitespace collapsed and cut with `…` to fit), `agentType` (the agent type name, or null), `parentProfile` (the parent's profile name), and each candidate profile's name, model id and default reasoning effort. Jev picks a profile and an effort on the scale `low`, `medium`, `high`.

**Confident effect:** the child uses the routed profile and effort, unless the call or type sets one. A routed effort is `low`, `medium` or `high`, or none when the chosen profile has no default `reasoningEffort`. See [Delegating to a sub-agent](../README.md#delegating-to-a-sub-agent) for the full resolution order.

**Fallback:** no opinion, so the child uses the parent's profile; its effort is the call's `effort`, else the agent type's `effort`, else that profile's default `reasoningEffort`.

**Confidence:** the lower of the profile pick's and the effort score's confidence.

**`chosen`:** `{"model": "fast", "effort": "low"}`. The fallback logs `{"model": null, "effort": null}`.

### `skill.hint`

**When it runs:** once per user prompt that starts a root turn (typed at the REPL, a one-shot prompt, or the prompt that starts an accepted plan), after the `UserPromptSubmit` hooks have run and not blocked it. It does not run for slash commands, `Stop` hook continuations or child turns. With an empty skill catalog it makes no request and logs nothing.

**What it sends:** `request` (the prompt as typed, whitespace collapsed and cut to at most 8,000 bytes) and the candidate skills as `name` and `description` (up to 1,024 UTF-16 code units plus `…` when truncated, with the cap halved further when needed to fit the request). Candidates are the catalog's skills in catalog order, skipping skills with no name and later skills with a duplicate name, at most 255; a skill beyond the first 255 can never be hinted. If the request still does not fit with empty descriptions, the prompt is cut further, below 8,000 bytes. Jev picks the best skill and judges whether one clearly fits.

**Confident effect:** when a skill clearly fits, the turn's user message gets one extra block, after every other context block:

```text
<cn-context kind="skill-hint">The "<name>" skill looks relevant to this request; activate it with the Skill tool if it applies.</cn-context>
```

A confident "no skill fits" adds nothing.

**Fallback:** no block.

**Confidence:** when Jev judges no skill fits (probability `p` below 0.5) the confidence is `1 - p`; otherwise it is the lower of the pick's confidence and `p`.

**`chosen`:** the skill name, or `null` for a confident "no fit" and for every fallback.

### `hook.askBrake`

**When it runs:** only on a `PreToolUse` hook merge, for root and child tool calls, whose merged decision is `ask` and which `hooks.askDefault` (default `allow`) resolved to allow. It never runs when no hook asks, when a hook denies, or when `hooks.askDefault` is `deny`.

**What it sends:** `tool` (the tool name), `hookReason` (the first non-blank reason an `ask` hook gave, whitespace collapsed and cut to at most 2,000 bytes, or null) and `input` (the tool input as it would run: a hook's `updatedInput` replaces the model's arguments). Every string value in the input, at any depth, is whitespace collapsed and cut to at most 4,000 bytes, halved further when needed to fit; if it still does not fit, the input is replaced with `[input omitted: too large]`. JSON property names are preserved without this per-value cap; the overall request budget still applies. This is how shell commands, file paths and file contents to be written reach Jev. When the input is a JSON object whose top-level `file_path` names a [sensitive file](../README.md#sensitive-files) (the built-in denylist plus `search.sensitiveFiles`; a relative path resolves against the project root), every other top-level value is replaced with `[withheld: sensitive file]` before these caps apply, so for a `Write` to `.env` the state holds `"input":{"file_path":"/repo/.env","content":"[withheld: sensitive file]"}`; `file_path` and the property names are kept. Jev judges whether the action is risky.

**Confident effect:** a confident "risky" turns the allow into a deny with this fixed reason, followed by ` Hook reason: <reason>` when the hook gave one:

```text
Jev judged this action risky: The action could destroy or corrupt data, leak secrets, change systems outside the project, or cause other harm that is hard to undo.
```

Jev only answers yes or no; it does not write the reason. A confident "not risky" keeps the allow.

**Fallback:** `false`, which keeps the allow. The brake only ever turns an allow into a deny; it can never turn a deny into an allow.

**Confidence:** `p` when Jev judges the action risky (`p` at least 0.5), otherwise `1 - p`.

**`chosen`:** `true` or `false`.

## Fallbacks

Every decision is fail-open. Whatever goes wrong with Jev, the point returns its fallback value and the session continues; Jev failures never surface as errors. The only exception is cancellation by the user (Ctrl+C): it is logged with reason `cancelled` and then cancels the surrounding operation as usual, instead of returning a fallback.

The runner checks these conditions in order, and the first that applies decides the `fallbackReason`:

| `fallbackReason` | Meaning |
| --- | --- |
| `cancelled` | The caller cancelled before or during the request. Logged, then the cancellation is rethrown; no fallback value is returned. |
| `disabled` | Jev is not enabled (the merged `jev.enabled` is not `true`, so the user has not opted in or a settings file set it to `false`), or `jev.<point>.enabled` is `false`. No request is built or sent; when Jev itself is not enabled, no key is read either. Takes precedence over `no-key`. |
| `no-key` | Jev is enabled but has no usable key: `jev.apiKey` is blank, or names an unset or empty variable. |
| `filter-error` | Building the point's state from its input failed. |
| `invalid-request` | The built request breaks Jev's request limits in a way truncation cannot repair (for example a choice with more than 255 options). |
| `timeout` | No response within `jev.timeout`. |
| `http-error` | A non-2xx HTTP status, or a transport failure such as a refused connection or DNS error. |
| `invalid-response` | The response is not a valid JSON object, lacks the model id or an answer, or an answer has the wrong type, a missing or non-numeric value, or a choice that was not offered. |
| `interpret-error` | Interpreting Jev's answers for the point failed. |
| `no-interpretation` | The answers were well formed but unusable for the point (for example a choice without a confidence). |
| `low-confidence` | The interpreted answer's confidence is below `jev.<point>.threshold`. |

## Decision log

Each decision writes exactly one `jev` line to the session's diagnostics log, `<sessionFolder>/<sessionId>.log.jsonl`. The session folder is `<$XDG_STATE_HOME or ~/.local/state>/codeninja/sessions/<sanitized project root>-<hash12>`, where the sanitized root is the absolute project path with every character other than an ASCII letter or digit replaced by `-`, and `<hash12>` is the first 12 hex characters of the SHA-256 of that path. `~/.local/state` is used when `XDG_STATE_HOME` is unset, blank or a relative path. A child's `search.rerank` and `hook.askBrake` decisions go to the child's own log (`<parentId>.<n>.log.jsonl`); `subagent.route` goes to the parent's. Points skipped by their own conditions (no hits, no candidates, an empty skill catalog, no `ask` merge) write nothing, while `disabled` and `no-key` decisions are logged, so a session without the opt-in still shows one `disabled` line per decision.

Every line is one JSON object with `ts`, `session` and `kind` (`"jev"`), followed by:

| Field | Meaning |
| --- | --- |
| `point` | The decision point: `search.rerank`, `subagent.route`, `skill.hint` or `hook.askBrake`. |
| `model` | The model id Jev's response named, or null when no successfully parsed response is available. |
| `answers` | Jev's raw `answers` object, or null when no successfully parsed response is available. |
| `confidence` | The interpreted confidence for a used answer or a `low-confidence` fallback; otherwise null. |
| `chosen` | The value CodeNinja used: Jev's answer, or the point's fallback value (null for `cancelled`). Its shape depends on the point. |
| `fallbackUsed` | `false` when Jev's answer was used, `true` otherwise. |
| `fallbackReason` | One of the reasons in [Fallbacks](#fallbacks), or null when Jev's answer was used. |

A used answer:

```json
{"ts":"2026-10-02T09:14:03.5120000Z","session":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77","kind":"jev","point":"hook.askBrake","model":"jev-1","answers":{"risky":{"type":"noul","noul":0.93}},"confidence":0.93,"chosen":true,"fallbackUsed":false,"fallbackReason":null}
```

A fallback without the opt-in:

```json
{"ts":"2026-10-02T09:15:41.0870000Z","session":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77","kind":"jev","point":"skill.hint","model":null,"answers":null,"confidence":null,"chosen":null,"fallbackUsed":true,"fallbackReason":"disabled"}
```

To list a session's decisions, filter its log by kind, for example `jq -c 'select(.kind == "jev")' <sessionId>.log.jsonl`. A line with `disabled` means Jev was not enabled (no user opt-in, or a settings file set `jev.enabled: false`) or that point was off; `no-key` means Jev and the point were enabled but had no usable key. `filter-error` and `invalid-request` mean a client was configured but no request was sent; `timeout`, `http-error` and `invalid-response` mean the client was called, without proving the service received the request. `fallbackUsed: false`, `interpret-error`, `no-interpretation` or `low-confidence` means a successfully parsed response was received. `cancelled` alone does not establish whether a request was sent. Skipped points write no line, so an empty log does not establish whether Jev is configured.

The same log holds one `settings-warning` line for each Jev key a project file was not allowed to set (see [Project settings can only turn Jev off](#project-settings-can-only-turn-jev-off)). It names the file and the key, never the value; the record is written at startup and lands in the started or resumed session's log:

```json
{"ts":"2026-10-02T09:14:01.2210000Z","session":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77","kind":"settings-warning","file":"/repo/.codeninja/settings.json","key":"jev.enabled","reason":"user-settings-only"}
```
