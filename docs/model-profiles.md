# Model profiles

A profile pairs a model with a [provider](../README.md#providers). Keep `endpoint`, `apiKey`, and `protocol` on the provider; put the model ID, sampling, reasoning effort, prompt variant, context window, and request extras on the profile.

CodeNinja ships 7 `main` profiles and 4 `sub` [harness profiles](../README.md#harness-profiles). On first run, if your [user settings directory](../README.md#settings) has no `settings.jsonc` or `settings.json`, it writes the shipped `profiles` into a new `settings.json`. Existing files are left alone, so pull newer defaults from `codeninja profiles defaults` when you want them. Shipped providers (`codeninja providers defaults`) stay built-in and aren't written to your settings file.

```sh
codeninja profiles                       # list merged profiles and effective settings
codeninja --profile "Claude Haiku 5.5"   # pick a profile for one run
codeninja profiles defaults              # print shipped profiles JSON
codeninja providers defaults             # print shipped providers JSON
```

Pick a profile with `--profile <name>`, `defaultProfile`, or `/profile` in the REPL (case-insensitive). Otherwise CodeNinja walks `profiles` and uses the first `main` entry whose `${VAR}` env vars or ChatGPT sign-in exist locally, without hitting the network. An explicit `--profile` or `defaultProfile` never falls back. CodeNinja exits `2` if the selected profile lacks credentials or no profile is usable. Omit `--profile` for default or automatic selection; an empty or whitespace-only name also exits `2`.

## Harness presets

Set top-level `harness` in settings, or pass `--harness <preset>` for one run, to limit the tools and repo map sent to the model. This leaves your profile, provider, effort, [trust decision, and permission mode](security.md) alone, and is unrelated to `sub` profiles.

```json
{
  "harness": { "preset": "custom", "tools": ["Read", "Grep", "Write"], "repoMapTokens": 256 }
}
```

| Preset | Tools in a trusted project | Repository map |
| --- | --- | --- |
| `standard` (default) | Full tool registry, including configured MCP tools | `codeIntel.repoMapTokens` (default `4096`) |
| `lean` | `Read`, `Grep`, `Edit`, `Write`, and the active shell | Up to `512` tokens (keeps smaller budgets) |
| `minimal` | `Bash` only, only inside a verified [Docker worker](isolation.md) with `--trust-project` | Off (positive overrides error) |
| `custom` | Explicit, non-empty `tools` array | Same default as `standard` |

- Preset names must match exactly. Keys merge user -> project -> project-local -> CLI, except changing `preset` resets to that preset's defaults and a higher `tools` array replaces the lower one whole. `harness.repoMapTokens` (non-negative integer; `0` disables the map) overrides `codeIntel.repoMapTokens`. Pass `--harness standard` to restore the full toolset. Restart after editing `settings.json`, and change paired keys (like `custom` and `tools`) directly in the file rather than `/config`, which rejects incomplete combinations.
- Only `custom` accepts `tools`: distinct, case-sensitive names from `Read`, `Grep`, `Glob`, `Search`, `Symbols`, `LSP`, `Write`, `Edit`, `Delete`, `Skill`, `Agent`, `ChatPost`, `ChatRead`, `RequestInput` (child-only), and the active shell (`Bash`, `Zsh` or `PowerShell` via `tools.shell`, else platform default). Unknown names, MCP aliases/dispatchers, inactive shells, and shell-only lists fail validation.
- Nonstandard presets don't start MCP servers, catalogue skills only when `Skill` is included, and advertise only native agent types (`Agent` calls routed to external CLIs, including `agents.runners["*"]`, are refused rather than rerouted). Edited prompts naming an excluded tool in backticks are rejected, and `/profile` keeps the current profile if a switch hits one.
- **Hiding tools is not sandboxing:** an allowed shell can still read or change files directly, while normal ask/edit gates, write scopes, hooks, and sensitive-file rules still apply. Restricted startup ignores project settings and intersects tools with `Read`, `Write`, `Edit`, `Delete` (no map, shell, or integrations; empty intersection errors). Plan mode requires `Write` on startup, resume, and mode switch. Without it, `Shift+Tab` cycles between ask and edit. If a chat wake would put a child in plan mode but its harness or agent type excludes `Write`, it runs in ask mode instead.
- `/context` shows the active preset and map budget, `--resume` uses the current invocation's harness settings rather than the session's old tool list, and sub-agents inherit the parent's tool ceiling and map.

See the [offline harness experiment](../tests/evals/README.md#controlled-rehearsals) to compare presets on one model.

## Profiles

### Shipped providers

These providers are available on every load (`codeninja providers defaults`). Redefining `providers.<name>` replaces the built-in entry for every profile on it. `openai` and `openrouter` have no starter profiles; add a profile with your chosen model to use either key. The `mistral` provider uses [Mistral's OpenAI-compatible endpoint](https://docs.mistral.ai/inference/conversations/chat-completion#openai-compatibility).

| Provider | Protocol | Endpoint | Auth |
|---|---|---|---|
| `zhipu` | `chat-completions` | `https://open.bigmodel.cn/api/paas/v4/` | `${ZHIPU_API_KEY}` |
| `deepseek` | `chat-completions` | `https://api.deepseek.com/v1` | `${DEEPSEEK_API_KEY}` |
| `moonshot` | `chat-completions` | `https://api.moonshot.cn/v1` | `${MOONSHOT_API_KEY}` |
| `openai` | `responses` | `https://api.openai.com/v1` | `${OPENAI_API_KEY}` |
| `openrouter` | `chat-completions` | `https://openrouter.ai/api/v1` | `${OPENROUTER_API_KEY}` |
| `mistral` | `chat-completions` | `https://api.mistral.ai/openai/v1` | `${MISTRAL_API_KEY}` |
| `fireworks` | `chat-completions` | `https://api.fireworks.ai/inference/v1` | `${FIREWORKS_API_KEY}` |
| `anthropic` | `anthropic` | `ANTHROPIC_BASE_URL` or `https://api.anthropic.com` | `${ANTHROPIC_API_KEY}` |
| `chatgpt` | `responses` | `https://chatgpt.com/backend-api/codex` | ChatGPT sign-in (`auth: "chatgpt"`) |
| `claude`, `agy`, `codex`, `opencode` | harness (built-in) | CLI default | CLI sign-in |

For HTTP providers, `endpoint` can be a base URL or the complete resource URL. CodeNinja appends `/chat/completions`, `/responses`, or `/v1/messages` only if missing, before any query string. For example, `https://gateway.example/v1?api-version=1` on `responses` posts to `https://gateway.example/v1/responses?api-version=1`.

### Shipped profiles

The shipped `main` profiles in fallback order. All set `type: "main"`, `editFormat: "searchReplace"` (`Edit`), and `loopLimit: 3`. Only `GPT Astra` sets `cost: "subscription"`.

| Profile | Provider | Model | `effort` (default first) | `sampling` | Prompt | `contextWindow` | `extras` |
|---|---|---|---|---|---|---|---|
| `GLM 5.4` | `zhipu` | `glm-5.4` | `high\|low\|medium\|xhigh` | `temperature: 1` | `glm` | `1000000` | `preserve_thinking: true` |
| `DeepSeek Flash` | `deepseek` | `deepseek-flash` | `high\|low\|xhigh\|max` | `temperature: 1` | `deepseek` | `1000000` | `preserve_thinking: true` |
| `Kimi K3.1 Pro` | `moonshot` | `kimi-k3.1-pro` | `high\|low\|max` | `temperature: 1`, `topP: 0.95` | `kimi` | `1048576` | `preserve_thinking: true` |
| `Mistral 5 Flash` | `mistral` | `mistral-5-flash` | `high\|low\|max` | none | `default` | `1048576` | none |
| `Qwen4 Max` | `fireworks` | `accounts/fireworks/models/qwen4-max` | `high\|low\|medium\|xhigh` | `temperature: 1`, `topP: 0.95`, `topK: 20` | `qwen` | `1000000` | `top_k: 20` |
| `GPT Astra` | `chatgpt` | `gpt-6.3-astra` | `high\|low\|medium\|xhigh` | none | `openai` | `272000` | none |
| `Claude Haiku 5.5` | `anthropic` | `claude-haiku-5-5` | `high\|low\|medium\|xhigh\|max` | none | `claude` | `1000000` | none |

Four `sub` harness profiles follow (`claude`, `agy`, `codex`, `opencode`). Each runs its external CLI with that CLI's own defaults (no `model`, `effort`, or `cost`) and includes a `description` for sub-agent routing via `Agent` (`model: "codex"`), an agent type's `model`, or `subagent.route`. Because `type` is `"sub"`, they're never picked for a root session.

### Customizing profiles

Profiles don't inherit from each other, so editing `GLM 5.4` won't touch other profiles. In a higher [settings](../README.md#settings) layer like a project file, a matching `name` replaces the whole profile, so keep every field you need. Here's `GLM 5.4` as shipped:

```json
{
  "name": "GLM 5.4",
  "type": "main",
  "provider": "zhipu",
  "model": "glm-5.4",
  "effort": "high|low|medium|xhigh",
  "sampling": { "temperature": 1 },
  "promptVariant": "glm",
  "editFormat": "searchReplace",
  "extras": { "preserve_thinking": true },
  "contextWindow": 1000000,
  "loopLimit": 3
}
```

Full schema is in [Profile fields](../README.md#profile-fields). The main knobs to know:

- `effort`: `|`-separated levels, default first; override via top-level `effort`, `--effort <level>`, or `/effort <level>`. Leave it unset to offer `low|medium|high|xhigh|max` without touching the provider default (`opencode` without `model` offers none). See [Reasoning effort](../README.md#reasoning-effort).
- In a root session, `extras` replaces whole request fields. For example, `"reasoning": { "summary": "auto" }` in `extras` drops the selected Responses effort. Sub-agents keep their resolved model and effort (including the provider default), preserving sibling fields such as `reasoning.summary` or other Anthropic `output_config` settings.
- With `--system-prompt`, CodeNinja rejects a non-null extra that would overwrite the system text: `extras.messages` for Chat Completions, `extras.instructions` for Responses, or `extras.system` for Anthropic. This check also applies on resume and to native forks inheriting the override, even when they select a different profile. Other extras work as usual.
- If a string `extras.model` overrides the model, reasoning replay checks the model sent in the request. The session saves a fingerprint of that override, not the expanded value. [Usage events](jsonl-output.md#field-details) still report the requested model before overrides.
- The [tmux status pane](../README.md#sub-agents-in-tmux-panes) updates immediately after `/effort` or `/profile`. It shows `provider default` when no level is sent. If `extras` replaces `reasoning_effort`, `reasoning.effort` or `output_config.effort`, the pane shows the override instead of the selected level. It displays `overridden` for values outside the profile and built-in level lists to avoid exposing arbitrary settings.
- `loopLimit`: positive integer capping identical back-to-back tool calls in one turn before CodeNinja tells the model to try something else. Separate from `tools.maxIterations` (unlimited by default).
- `contextWindow`: positive integer used locally (unless the [model-facing meter](model-meter.md) is on) by [`/context`](../README.md#context), the context meter, `context.warnPercent` (default `60`), and one-shot [automatic handoff](../README.md#automatic-handoff) (`context.handoffPercent`, default `80`). Without it, counts show without percentages and one-shot auto-handoff is off. Check the limit at your provider: third-party hosts sometimes serve smaller windows than the vendor.

Profiles missing `${VAR}` or ChatGPT sign-in are skipped during fallback and `subagent.route`. Block providers from sub-agents with `agents.routing.deniedProviders` ([Delegating to a sub-agent](../README.md#delegating-to-a-sub-agent)). Settings outside `profiles` (like `codeIntel.repoMapTokens`, `context.warnPercent`, `context.handoffPercent`) apply globally ([Settings](../README.md#settings)).

### Session usage and API pricing

`/usage` shows cumulative calls, tokens, cache reads/writes, cache hit %, and estimated USD spend for main, children, and total (unlike `/context`, which shows the next request). Failed streams and internal calls (repairs, goal checks, handoff notes, child runs) count too. For scripts, use [JSONL `usage` events](jsonl-output.md#field-details).

Shipped profiles have no prices. Add `pricing` (USD per million tokens, `0` to `1,000,000`) to estimate spend. These are example rates, not quotes:

```json
{
  "name": "my-api",
  "type": "main",
  "provider": "my-gateway",
  "model": "my-model",
  "pricing": { "version": 1, "input": 2, "cachedInput": 0.50, "output": 10 }
}
```

- `version` (positive integer; bump when updating rates), `input`, and `output` are required; `cachedInput` and `cacheWrite` default to `input`. Harness profiles can't set `pricing`, invalid values fail validation, and `pricing` is local only (unrelated to `cost`). Remove it to turn estimates off.
- Provider-reported nonnegative `usage.cost_usd` overrides local rates (unqualified `cost` is ignored). Otherwise cache reads and writes are subtracted from input before charging fresh input, and output includes reasoning tokens. At the example rates, 1,000 input (800 cached) + 100 output = `$0.0018`, or `$0.0019` if 100 fresh tokens are `"cacheWrite": 3`.
- `?` means unknown, `-` means no calls, and `*` marks a partial total or percentage. Cache hit % is total cache reads over total input across calls reporting both. Cost is unknown if rates or counts are missing, `extras.model` is set, `extras.streamUsage: false` hides usage, or the profile is a subscription (`cost: "subscription"` or ChatGPT sign-in). External CLIs mark coverage incomplete without claiming a price; Jev, tools, hooks, pricing tiers, and taxes aren't tracked.
- Totals persist in `<sessionId>.usage` next to the transcript (metadata and counters only, no prompts or keys) and reload on `/resume` or `--resume` without repricing. Switching profiles affects new calls only. `/clear`, handoff, conversation forks and recovered copies start at zero; handoff notes stay on the old session. Forked `Agent` history adds no charges, and cancelled requests may be missing.
- An empty or newly copied session need not have a ledger. A missing ledger after a local prompt, or an invalid record, marks history incomplete. If an append fails, live totals still include the call. CodeNinja tries to leave a private `<sessionId>.usage.incomplete` marker so a later resume won't treat partial totals as complete. A new child starts with its own clean meter, even if aggregate history has gaps.

### Security notes

- Use `${VAR}` references instead of literal secrets. `codeninja profiles` redacts `apiKey`, `header:*`, and `extras.headers` unless a value is a single `${VAR}` reference.
- Project settings can redefine any profile or provider (including shipped ones) and send your `${VAR}` key to another endpoint. Review `providers` and `profiles` before running in an untrusted repo.

## The ChatGPT subscription profile

`GPT Astra` uses a ChatGPT subscription instead of an API key (`responses` protocol, `openai` prompt):

```sh
codeninja login chatgpt                  # add --device in headless or SSH sessions
codeninja --profile "GPT Astra"
```

Without a sign-in (CodeNinja's or an unexpired Codex CLI sign-in), starting or resuming exits with code 2. `codeninja profiles` always prints `Needs: codeninja login chatgpt` without reading credentials. See [Sign in with ChatGPT](../README.md#sign-in-with-chatgpt) and [The `responses` protocol](../README.md#the-responses-protocol).

### Limitations and unverified status

This profile has only run against recorded streams, not live against ChatGPT (the Responses client has only run live with an API key on Moonshot).

- Codex CLI sends "Responses Lite" (`instructions` and `tools` inside `input`, header `x-openai-internal-codex-responses-lite: true`, `parallel_tool_calls: false`), while CodeNinja sends standard Responses requests (`instructions` and `tools` top-level, `parallel_tool_calls: true`). If ChatGPT rejects standard requests, profile settings can't work around it.
- `--device` login, encrypted reasoning replay, token tracking, `--resume`, and the `272000` context window are unverified live.
- Override other body fields by name or headers as `"header:<name>"` in `extras`, including `parallel_tool_calls`, `reasoning.summary` (default `"auto"`), `originator` (default `codex_cli_rs`), and `User-Agent` (default `codeninja/<version>`). You can also tune `sampling`, `effort`, `loopLimit`, and the `openai` prompt (`codeninja prompt edit openai`).

```json
{
  "extras": {
    "parallel_tool_calls": false,
    "header:originator": "<originator>",
    "header:User-Agent": "<user-agent>"
  }
}
```

### Auth and security

Uses the Codex CLI OAuth flow, which isn't officially supported for third-party tools and can break anytime. Credentials live in `$XDG_STATE_HOME/codeninja/auth.json` (`0600`), outside your config directory so they stay out of synced dotfiles. Keep it private and run `codeninja logout chatgpt` to delete it.

### The live run (prepared)

To test this profile against the [end-to-end fixture](../tests/e2e/README.md#a-run-with-a-chatgpt-sign-in), mount a private (`chmod 700`) state directory as `XDG_STATE_HOME` so login and test containers share `auth.json`, use a fresh output directory per run, and run `codeninja logout chatgpt` afterward. `success_signal.py` exits `0` on pass; check `session-1.stderr.txt` and `sessions/*.log.jsonl` on failure.

## The Claude profiles

The starter profile `Claude Haiku 5.5` uses `anthropic` (`protocol: "anthropic"`, `${ANTHROPIC_API_KEY}`, `promptVariant: "claude"`). Requests go to `https://api.anthropic.com/v1/messages` by default; set `ANTHROPIC_BASE_URL` (without `/v1`) for a proxy or gateway. See [The `anthropic` protocol](../README.md#the-anthropic-protocol).

- Leave `sampling` unset on Claude 5: Anthropic returns HTTP 400 for non-default `temperature`, `topP`, or `topK`.
- `max_tokens` defaults to `32000` (thinking plus answer); override via `"extras": { "max_tokens": 64000 }`.
- Adaptive thinking is on by default (`effort` `low` to `max`). Older Claude models reject it, so override `thinking` in `extras`:

```json
{
  "extras": {
    "thinking": { "type": "enabled", "budget_tokens": 8000 }
  }
}
```

- `claude` harness sub-agents inherit your environment, so exporting `ANTHROPIC_API_KEY` or `ANTHROPIC_BASE_URL` can make Claude Code children use that key and endpoint instead of Claude Code's own sign-in.

### Verification status

`Claude Haiku 5.5` passed live checks for single-turn requests, `Read`, prompt caching, signed thinking replay, `--resume`, and `ANTHROPIC_BASE_URL`.

Implemented from docs and recorded streams (unverified live): `redacted_thinking`, first-event SSE error retries (`rate_limit_error`, `api_error`, `timeout_error`, `overloaded_error`), text or tool calls interleaved with thinking blocks, and forced `tool_choice` with adaptive thinking.

## Provider findings

### Verified providers and quirks

- Earlier Fireworks profiles passed the [fixture runs](#runs). Fireworks rejected `preserve_thinking` (HTTP 400), so the Qwen4 Max profile omits it.
- Moonshot's international endpoint (`https://api.moonshot.ai/v1`) works for `kimi-k3` on `chat-completions`, `responses`, and `anthropic` (including `preserve_thinking`, usage streaming, and `reasoning_content` replay). Kimi K3 requires `top_p: 0.95` (Moonshot rejects `1.0` with HTTP 400; Fireworks accepts `0.95`). Keys are region-specific (`api.moonshot.ai` keys won't work on the shipped `api.moonshot.cn` endpoint and vice versa), so override `providers.moonshot` or add a [custom provider](../README.md#custom-providers):

```json
{
  "providers": {
    "moonshot": {
      "endpoint": "https://api.moonshot.ai/v1",
      "apiKey": "${MOONSHOT_API_KEY}"
    }
  }
}
```

- [DeepSeek's API](https://api-docs.deepseek.com/quick_start/pricing) serves V4.1 Flash 1214 as `deepseek-flash`. This is a rolling API name, not a version pin. The profile offers `low`, `high`, `xhigh`, and `max` (Together rejected `medium` with HTTP 400).

### Unverified vendor endpoints and workarounds

The Zhipu, DeepSeek, Moonshot China, Mistral and Fireworks Qwen4 Max starter profiles haven't been tested live. Support for `stream_options.include_usage`, `preserve_thinking`, `reasoning_effort`, `top_k`, and `reasoning_content` replay varies by endpoint.

Workarounds when a Chat Completions endpoint rejects a field:

- `stream_options`: add `"streamUsage": false` to `extras` (omits `stream_options`; token counts may go missing from logs).
- `reasoning_effort`: remove `effort` from the profile and leave session effort unset.
- `preserve_thinking` or `top_k`: remove the key from `extras`.
- `reasoning_content` replay: can't be disabled on the same model and protocol (stripped only when switching models or protocols).

## Tuning decisions

Shipped `main` profiles use vendor-recommended sampling, default to `high` effort, and use `editFormat: "searchReplace"` (`Edit`). Because DeepSeek omits `medium`, asking a DeepSeek sub-agent for `medium` fails, while a session preference of `medium` falls back to `high`.

All seven workflow prompts (`default`, `glm`, `deepseek`, `kimi`, `qwen`, `openai`, `claude`) share the base rules (use tools over guessing, prefer search tools over shell, read before `Edit`, don't repeat failed calls unchanged, terse replies, no time or token limit, reply in the user's language, English by default), plus per-model rules:

- `glm`: keep reasoning and answers in the user's language (no unprompted Chinese).
- `deepseek`: stay brief between tool calls.
- `kimi`: put tool calls only in the tool-call field, not in text or reasoning.
- `qwen`: no XML or `<tool_call>` syntax in answers.
- `openai`: edit with `Edit`/`Write`, delete with `Delete`, run commands with `Bash` (no patch or plan-update tool).
- `claude`: `openai` tool rules, reminders that CodeNinja isn't Claude Code (no built-in to-do/notebook/web tools; spawn sub-agents via `Agent`; use exact schema arg names), and no unrequested summary/notes/doc files.
- `default` (when `promptVariant` is omitted or blank): `openai` tool rules, tool calls only in the tool-call field, and stay in the user's language.

CodeNinja replaces `` `Bash` `` in the active prompt with the selected shell tool name at runtime, including in user and project overrides. That means `` `Zsh` `` by default on macOS and `` `PowerShell` `` on Windows. The prompt files stay unchanged. See [Shell tool](../README.md#shell-tool) and [Prompts](../README.md#prompts).

## Descriptive prompt experiment

Set `"promptVariant": "descriptive"` on an API profile to try the candidate prompt; restore the old value to opt out (omitting `promptVariant` picks `default`, not a model-specific prompt). No shipped profile opts in.

Check the active source with `codeninja prompt list` and print the Markdown (before runtime substitutions) with `codeninja prompt show descriptive`. In a trusted project, `.codeninja/prompts/descriptive.md` beats the user copy, which beats the [embedded text](../src/CodeNinja/Prompts/descriptive.md) (seeding keeps existing edits; restricted startup skips the project layer).

Instead of prescribing a search, delegation, or verification flow, `descriptive` just lays out the working directory, active shell (when exposed), tool schemas, mode limits, and how to end a turn. It keeps the default style, language, absolute path rules, project instructions, skill catalog, and repo map, and can't grant permissions or bypass hooks.

### Reproduce offline

From the repo root with the [evaluation prerequisites](../tests/evals/README.md#offline-reproduction), using fresh output dirs per run:

```sh
dotnet build CodeNinja.slnx
for pair in glm-standard glm-lean kimi-standard kimi-lean; do
  python3 -B tests/evals/run.py offline --experiment "$pair" --out "tests/evals/out/$pair"
done
```

The [offline runner](../tests/evals/README.md#controlled-rehearsals) swaps only `promptVariant` on a synthetic fixture (no credentials) to check Chat Completions request construction at `high` effort.

### Decision by profile

**Model quality has not been evaluated.** Earlier offline scripted runs passed 6/6 for `GLM-5.3` (`glm` vs `descriptive`) and `Kimi K3` (`kimi` vs `descriptive`) on both `standard` and `lean` harnesses, checking request construction only. The current profiles, `GLM 5.4` and `Kimi K3.1 Pro`, keep their model-specific prompts until live trials justify a change.

## Runs

The four previous Fireworks profiles (`fireworks/glm-5.3`, `fireworks/deepseek-v4.1-flash`, `fireworks/kimi-k3`, `fireworks/qwen3.8`) passed the end-to-end fixture workflow (plan mode, `Edit`, tests, skills, MCP tools, `--resume`) with zero protocol errors, zero repair retries, zero `Edit` failures, and 74-87% prompt cache hits.

Completed requests and timeouts are logged as `provider` entries in `<sessionId>.log.jsonl` (user cancellations aren't logged). See [success-signal.md](success-signal.md#reproducing) for full runs and how to reproduce them.
