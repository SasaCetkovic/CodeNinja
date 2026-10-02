# Jev decisions

> **Data sent to TypeSafe.** By default, Jev is on when a nonblank `TYPESAFE_API_KEY` is set in CodeNinja's environment; no setting is needed, unless settings override the key or disable the decision points. While it is on, CodeNinja sends prompt-derived data to `https://api.typesafe.ai`: your prompts, search snippets (query, file paths, including absolute paths for hits outside the project, line numbers and line text), skill names and descriptions, delegated task text, agent type names, the parent profile name and every candidate profile's name and model id, tool names, tool inputs (for example shell commands and file contents a tool would write) and the free-text reasons hooks give. To opt out, unset `TYPESAFE_API_KEY`, set `jev.apiKey` to `""`, or set `enabled: false` on individual decision points; a settings opt-out can be undone by a higher settings layer. See [Turning Jev on and off](#turning-jev-on-and-off).

Jev is the TypeSafe System One model. CodeNinja asks it four small questions at fixed decision points: how to order search hits, which profile and effort a delegated child should use, whether a skill fits the user's prompt, and whether a tool call a hook wanted confirmed is risky. Each decision is fail-open: when Jev is off, slow, failing or not confident enough, CodeNinja does exactly what it would do without Jev.

## Turning Jev on and off

`jev.apiKey` defaults to `${TYPESAFE_API_KEY}`. `${VAR}` references expand from the CodeNinja process environment at startup (each REPL or one-shot run). When the variable is unset or empty, or the key is blank, CodeNinja creates no Jev client: no request is ever sent, and every decision for an enabled point falls back with reason `no-key`. A key can also name another variable:

```json
{
  "jev": {
    "apiKey": "${MY_JEV_KEY}"
  }
}
```

A project settings file can point `jev.apiKey` at any environment variable, such as `${SOME_SECRET}`, and that variable's value is then sent as the Bearer token to `api.typesafe.ai`; review the `jev` settings of untrusted repositories before running CodeNinja in them.

Jev can be turned off in three ways:

- Set `"jev": { "apiKey": "" }` in settings. This turns Jev off even when `TYPESAFE_API_KEY` is exported.
- Unset `TYPESAFE_API_KEY` (or the variable `jev.apiKey` names) before starting CodeNinja.
- Set `enabled: false` on a decision point. That point sends nothing and falls back with reason `disabled`, even when no key is configured; the other points are unaffected.

A settings opt-out holds only until a higher layer sets the same key: a user-level `"apiKey": ""` or `enabled: false` is overridden by a project `.codeninja/settings.json` or `.codeninja/settings.local.json` that sets `apiKey` or `enabled: true`. Unsetting `TYPESAFE_API_KEY` works when the effective `jev.apiKey` retains its default. If settings select another variable, unset that variable instead; a literal key is unaffected by unsetting environment variables. Set `"jev": { "apiKey": "" }` in `.codeninja/settings.local.json` (the highest layer for `jev`) to opt out regardless of lower-layer keys.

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

Jev settings live under `jev` in `$XDG_CONFIG_HOME/codeninja/settings.json` (default `~/.config/codeninja/settings.json`), the project's `.codeninja/settings.json` or `.codeninja/settings.local.json`. `.claude/settings*.json` files contribute hooks only and cannot configure Jev.

| Key | Type | Default | Validation |
| --- | --- | --- | --- |
| `jev.timeout` | integer (seconds) | `2` | Positive integer. Values above one day are clamped to one day. |
| `jev.preview` | boolean | `false` | Boolean. `true` uses `jev-preview` and ignores `jev.model`. |
| `jev.model` | string | `jev-latest` | String. A blank value uses `jev-latest`. |
| `jev.apiKey` | string | `${TYPESAFE_API_KEY}` | String. `${VAR}` references expand from the environment; blank means no client. |
| `jev.search.rerank.threshold` | number | `0.7` | Number in [0, 1]. |
| `jev.search.rerank.enabled` | boolean | `true` | Boolean. |
| `jev.subagent.route.threshold` | number | `0.7` | Number in [0, 1]. |
| `jev.subagent.route.enabled` | boolean | `true` | Boolean. |
| `jev.skill.hint.threshold` | number | `0.7` | Number in [0, 1]. |
| `jev.skill.hint.enabled` | boolean | `true` | Boolean. |
| `jev.hook.askBrake.threshold` | number | `0.7` | Number in [0, 1]. |
| `jev.hook.askBrake.enabled` | boolean | `true` | Boolean. |

An unset `enabled` means `true`. `threshold` is the minimum confidence Jev's answer needs to be used; an answer with confidence at or above it is used, anything lower falls back with `low-confidence`. An unknown key under `jev`, a wrong value type or an out-of-range value is a settings error naming the file and key.

A complete example:

```json
{
  "jev": {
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

`jev` is set only in settings files; no command-line flag sets a `jev` key. Settings layers merge from user to project to project local, key by key: a higher layer overrides only the keys it sets, down to an individual point's `threshold` or `enabled`. For example, a user file that sets `jev.timeout` and a project file that sets only `jev.skill.hint.enabled: false` together give both. An empty string is a value, so `"apiKey": ""` in a higher layer overrides a key from a lower one.

## Requests

Each decision makes at most one `POST https://api.typesafe.ai/v1/systemone` request with `Authorization: Bearer <key>` and a JSON body `{model, state, questions}`. `model` is the resolved model, `state` is the point's filtered state text described below, and `questions` holds the point's one or two questions. The endpoint is fixed: there is no endpoint or proxy setting. There are no retries. The request runs under `jev.timeout`; the point falls back when it expires.

The state plus the longest question must fit in 32,000 UTF-8 bytes. Each point first shortens its own fields (snippets, descriptions, task text, tool input strings) to fit; as a last resort the state is cut and ends with `…[truncated]`. A choice question has at most 255 options.

Decisions run inline, so a slow Jev adds up to `jev.timeout` to the step that waits on it: a Search call, an `Agent` call, the start of a turn, or a tool call a hook asked about. The timeout applies per decision: a `Search` or `Agent` call that first passes `hook.askBrake` can then wait for `search.rerank` or `subagent.route`, adding up to roughly twice `jev.timeout`.

## Decision points

### `search.rerank`

**When it runs:** on every `Search` tool call, in the root session and in children, that finds at least one hit. With no hits it makes no request and logs nothing. The shortlist is the deduplicated text and symbol hits in Grep order (file path by ordinal comparison, then line number), at most 255; when a text hit and a symbol hit share a file and line, the text hit is kept.

**What it sends:** the search query and every shortlisted hit as `id` (`h1`, `h2`, … in Grep order), `at` (the project-relative `file:line`, or the absolute path for a file outside the project) and `text` (the matching line, whitespace collapsed, up to 200 UTF-16 code units plus `…` when truncated, with the cap halved further when needed to fit the request). Jev picks the best hit and judges whether any hit answers the query.

**Confident effect:** the hits are reordered with Jev's pick first and the rest by Jev's probabilities (ties keep Grep order). When Jev judges that no hit answers the query, the result is still reordered and starts with a `no relevant hits` line. `head_limit` applies after reordering.

**Fallback:** Grep order with no `no relevant hits` line, exactly as without Jev.

**Confidence:** when Jev judges no hit relevant (probability `p` below 0.5) the confidence is `1 - p`; otherwise it is the lower of the pick's confidence and `p`.

**`chosen`:** `{"order": ["h2", "h1", …], "noRelevantHits": false}`. The fallback logs the Grep order. Hits and snippets are never logged.

### `subagent.route`

**When it runs:** on an `Agent` call when neither the call's `model` nor the agent type's `model` fixes the child profile. The parent decides it before the child exists, so it is logged in the parent session log. It makes no request and logs nothing when there are no resolvable configured profiles, or only one and that profile has no default `reasoningEffort` (nothing to choose). Candidates are the configured profiles in settings order, skipping aliases and profiles that do not resolve (for example an unset API-key variable), at most 255.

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

**What it sends:** `tool` (the tool name), `hookReason` (the first non-blank reason an `ask` hook gave, whitespace collapsed and cut to at most 2,000 bytes, or null) and `input` (the tool input as it would run: a hook's `updatedInput` replaces the model's arguments). Every string value in the input, at any depth, is whitespace collapsed and cut to at most 4,000 bytes, halved further when needed to fit; if it still does not fit, the input is replaced with `[input omitted: too large]`. JSON property names are preserved without this per-value cap; the overall request budget still applies. This is how shell commands, file paths and file contents to be written reach Jev. Jev judges whether the action is risky.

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
| `disabled` | `jev.<point>.enabled` is `false`. No request is built or sent. Takes precedence over `no-key`. |
| `no-key` | No usable key: `jev.apiKey` is blank, or names an unset or empty variable. |
| `filter-error` | Building the point's state from its input failed. |
| `invalid-request` | The built request breaks Jev's request limits in a way truncation cannot repair (for example a choice with more than 255 options). |
| `timeout` | No response within `jev.timeout`. |
| `http-error` | A non-2xx HTTP status, or a transport failure such as a refused connection or DNS error. |
| `invalid-response` | The response is not a valid JSON object, lacks the model id or an answer, or an answer has the wrong type, a missing or non-numeric value, or a choice that was not offered. |
| `interpret-error` | Interpreting Jev's answers for the point failed. |
| `no-interpretation` | The answers were well formed but unusable for the point (for example a choice without a confidence). |
| `low-confidence` | The interpreted answer's confidence is below `jev.<point>.threshold`. |

## Decision log

Each decision writes exactly one `jev` line to the session's diagnostics log, `<sessionFolder>/<sessionId>.log.jsonl`. The session folder is `<$XDG_STATE_HOME or ~/.local/state>/codeninja/sessions/<sanitized project root>-<hash12>`, where the sanitized root is the absolute project path with every character other than an ASCII letter or digit replaced by `-`, and `<hash12>` is the first 12 hex characters of the SHA-256 of that path. A child's `search.rerank` and `hook.askBrake` decisions go to the child's own log (`<parentId>.<n>.log.jsonl`); `subagent.route` goes to the parent's. Points skipped by their own conditions (no hits, no candidates, an empty skill catalog, no `ask` merge) write nothing, while `disabled` and `no-key` decisions are logged.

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

A fallback without a key:

```json
{"ts":"2026-10-02T09:15:41.0870000Z","session":"0199a3b2-7c41-7e2a-9d10-5b3f8e2c1a77","kind":"jev","point":"skill.hint","model":null,"answers":null,"confidence":null,"chosen":null,"fallbackUsed":true,"fallbackReason":"no-key"}
```

To list a session's decisions, filter its log by kind, for example `jq -c 'select(.kind == "jev")' <sessionId>.log.jsonl`. A line with `no-key` means the enabled point had no usable key; `disabled` means that point was off. `filter-error` and `invalid-request` mean a client was configured but no request was sent; `timeout`, `http-error` and `invalid-response` mean the client was called, without proving the service received the request. `fallbackUsed: false`, `interpret-error`, `no-interpretation` or `low-confidence` means a successfully parsed response was received. `cancelled` alone does not establish whether a request was sent. Skipped points write no line, so an empty log does not establish whether Jev is configured.
