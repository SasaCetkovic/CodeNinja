# Model profiles

A profile pairs one model with one provider definition. The provider supplies the endpoint, protocol, and authentication (see [Providers](../README.md#providers)); the profile sets the model id, sampling, reasoning effort, prompt variant, context window, and request extras. (`endpoint`, `apiKey`, and `protocol` belong on the provider, not on a profile.)

CodeNinja ships 13 `main` profiles and 4 `sub` [harness profiles](../README.md#harness-profiles). If neither `settings.jsonc` nor `settings.json` exists in your [user settings directory](../README.md#settings), CodeNinja writes the shipped `profiles` array into a new `settings.json` on first load. Existing settings files are never modified, so copy updates from `codeninja profiles defaults` when you want a newer release's tuning. Shipped providers stay in the built-in defaults layer (`codeninja providers defaults`) and are never written to your settings file.

```sh
codeninja profiles                       # list merged profiles and effective settings
codeninja --profile "Claude Sonnet 5.5"  # pick a profile for one run
codeninja profiles defaults              # print shipped profiles JSON
codeninja providers defaults             # print shipped providers JSON
```

Pick a profile with `--profile <name>`, `defaultProfile` in settings, or `/profile` in the REPL (names match ignoring case). If you don't pick one, CodeNinja uses the first usable `main` profile in `profiles` order whose required `${VAR}` environment variables (or ChatGPT sign-in) are available, checked locally with no network requests. When an earlier profile is skipped, CodeNinja writes a `startup-note` record to `<sessionId>.log.jsonl` instead of printing to the terminal. An explicit `--profile` or `defaultProfile` never falls back: missing credentials exit with code 2. Startup also exits with code 2 if no profiles are defined or none is usable.

## Harness presets

Use a top-level `harness` object in settings, or select a preset for one invocation with `--harness`. This changes the schemas and repository context sent to a model, not the profile, provider, effort, [trust decision or permission mode](security.md). It is unrelated to the `sub` profiles that run other CLIs.

```json
{
  "harness": { "preset": "custom", "tools": ["Read", "Grep", "Write"], "repoMapTokens": 256 }
}
```

| Preset | Tools in a trusted project | Repository map |
| --- | --- | --- |
| `standard` (default) | Existing complete registry, including configured MCP exposure | `codeIntel.repoMapTokens` (default 4096) |
| `lean` | `Read`, `Grep`, `Edit`, `Write` and the selected shell | At most 512 tokens; honors smaller budgets |
| `minimal` | Only `Bash`, only inside a verified [Docker worker](isolation.md) with `--trust-project` | Off; a positive override is an error |
| `custom` | Explicit, nonempty `tools` array | Same default as `standard` |

- Use exact preset names. `harness.repoMapTokens` is an optional non-negative integer overriding the `codeIntel` budget; zero skips the map. A preset change starts with that preset's defaults. Otherwise keys inherit in the usual user → project → project-local → CLI order, and a higher `tools` list replaces the whole lower one. Restart after editing settings. Change related keys together in `settings.json` (for example, `custom` and its tool list): `/config` rejects incomplete combinations, even if a higher layer would mask them. `--harness standard` switches back to the full registry.
- Only `custom` accepts `tools`. Use distinct, case-sensitive names: `Read`, `Grep`, `Glob`, `Search`, `Symbols`, `LSP`, `Write`, `Edit`, `Delete`, `Skill`, `Agent`, `ChatPost`, `ChatRead`, `RequestInput` (child-only), and the selected shell (`Bash` or `PowerShell` per `tools.shell`, platform default otherwise). Unknown names, private repair handlers, MCP aliases and dispatchers, the other shell, and shell-only custom lists are errors. Nonstandard presets do not start MCP servers or delegate to external CLIs. An `Agent` call routed to an external runner (including by `agents.runners["*"]`) is refused, not rerouted. Only native agent types are advertised.
- Restricted startup ignores project settings and intersects exposure with `Read`, `Write`, `Edit`, `Delete`. No map, shell or integrations are restored. An empty intersection is an error. Plan mode requires `Write` at startup, on resume and when changing modes. Ask and edit retain the ordinary gates, write scopes, hooks and sensitive-file rules. Hiding tools is **not** sandboxing: a permitted shell command can still read or change files independently of file tools.
- Shipped prompt instructions naming omitted tools are adapted or dropped in memory; no prompt files are rewritten. An edited prompt explicitly naming an unavailable tool in backticks is rejected. Project instructions and other operator-authored text are not rewritten. Skills are catalogued only with `Skill`.
- `/context` reports the nonstandard preset, map budget, schema count and estimated component sizes. Requests reuse the frozen schemas and map. `/profile` rebuilds the prefix for the selected profile against that same snapshot; incompatible switches leave the old profile active. Resume rebuilds under the current invocation's settings, not the historical tool list. Existing history is not rewritten. Fresh children get their own prompt variant; forked children reuse the parent prefix. Both inherit the parent's tool ceiling and map, with the ordinary child restrictions still enforced.

For a repeatable comparison on one model and effort, see the [offline harness experiment](../tests/evals/README.md#controlled-rehearsals). Scripted results check request construction, not model quality.

## Profiles

### Shipped providers

Shipped profiles reference these built-in providers (`codeninja providers defaults`). Redefining a provider under `providers.<name>` in any settings layer replaces the built-in definition for every profile on it.

| Provider | Protocol | Endpoint | Auth |
|---|---|---|---|
| `zhipu` | `chat-completions` | `https://open.bigmodel.cn/api/paas/v4/` | `${ZHIPU_API_KEY}` |
| `deepseek` | `chat-completions` | `https://api.deepseek.com/v1` | `${DEEPSEEK_API_KEY}` |
| `moonshot` | `chat-completions` | `https://api.moonshot.cn/v1` | `${MOONSHOT_API_KEY}` |
| `dashscope` | `chat-completions` | `https://dashscope.aliyuncs.com/compatible-mode/v1` | `${DASHSCOPE_API_KEY}` |
| `fireworks` | `chat-completions` | `https://api.fireworks.ai/inference/v1` | `${FIREWORKS_API_KEY}` |
| `anthropic` | `anthropic` | `ANTHROPIC_BASE_URL` or `https://api.anthropic.com` | `${ANTHROPIC_API_KEY}` |
| `chatgpt` | `responses` | `https://chatgpt.com/backend-api/codex` | ChatGPT sign-in (`auth: "chatgpt"`) |
| `claude`, `agy`, `codex`, `opencode` | harness (built-in) | CLI default | CLI sign-in |

### Shipped profiles

The 13 shipped `main` profiles appear below in default fallback order. Every one sets `type: "main"`, `editFormat: "searchReplace"` (`Edit`), and `loopLimit: 3`. Only `chatgpt/gpt-6.1-sol` sets `cost` (`subscription`), and none sets `description`.

| Profile | Provider | Model | `effort` (default first) | `sampling` | Prompt | `contextWindow` | `extras` |
|---|---|---|---|---|---|---|---|
| `GLM-5.3` | `zhipu` | `glm-5.3` | `high\|low\|medium\|xhigh` | `temperature: 1` | `glm` | `1000000` | `preserve_thinking: true` |
| `DeepSeek-V4.1-Flash` | `deepseek` | `deepseek-flash` | `high\|low\|xhigh\|max` | `temperature: 1` | `deepseek` | `1000000` | `preserve_thinking: true` |
| `Kimi K3` | `moonshot` | `kimi-k3` | `high\|low\|medium\|xhigh` | `temperature: 1`, `topP: 0.95` | `kimi` | `1048576` | `preserve_thinking: true` |
| `Qwen3.8` | `dashscope` | `qwen3.8` | `high\|low\|medium\|xhigh` | `temperature: 1`, `topP: 0.95` | `qwen` | `1000000` | `preserve_thinking: true`, `top_k: 20` |
| `fireworks/glm-5.3` | `fireworks` | `accounts/fireworks/models/glm-5p3` | `high\|low\|medium\|xhigh` | `temperature: 1` | `glm` | `1048576` | none |
| `fireworks/deepseek-v4.1-flash` | `fireworks` | `accounts/fireworks/models/deepseek-v4p1-flash` | `high\|low\|xhigh\|max` | `temperature: 1` | `deepseek` | `1048576` | none |
| `fireworks/kimi-k3` | `fireworks` | `accounts/fireworks/models/kimi-k3` | `high\|low\|medium\|xhigh` | `temperature: 1`, `topP: 0.95` | `kimi` | `1048576` | none |
| `fireworks/qwen3.8` | `fireworks` | `accounts/fireworks/models/qwen3p8-2p4t-a95b` | `high\|low\|medium\|xhigh` | `temperature: 1`, `topP: 0.95` | `qwen` | `262144` | `top_k: 20` |
| `chatgpt/gpt-6.1-sol` | `chatgpt` | `gpt-6.1-sol` | `high\|low\|medium\|xhigh` | none | `openai` | `272000` | none |
| `Claude Opus 5.5` | `anthropic` | `claude-opus-5-5` | `high\|low\|medium\|xhigh\|max` | none | `claude` | `1000000` | none |
| `Claude Fable 5.1` | `anthropic` | `claude-fable-5-1` | `high\|low\|medium\|xhigh\|max` | none | `claude` | `1000000` | none |
| `Claude Sonnet 5.5` | `anthropic` | `claude-sonnet-5-5` | `high\|low\|medium\|xhigh\|max` | none | `claude` | `1000000` | none |
| `Claude Haiku 5.5` | `anthropic` | `claude-haiku-5-5` | `high\|low\|medium\|xhigh\|max` | none | `claude` | `1000000` | none |

Four `sub` harness profiles follow the `main` list: `claude`, `agy`, `codex`, and `opencode`. Each runs its external CLI with that CLI's own default model and effort (no `model`, `effort`, or `cost` set) and includes a short `description` for sub-agent routing. Sub-agents reach them via `Agent` (`model: "codex"`), an agent type's `model`, or `subagent.route`. Because they have `type: "sub"`, CodeNinja never picks them for a root session.

### Customizing profiles

Each profile stands alone: editing `GLM-5.3` does not affect `fireworks/glm-5.3`. In a higher [settings](../README.md#settings) layer (such as a project file), a profile with the same name replaces the lower one whole, so repeat every field you want to keep. Here is `GLM-5.3` as shipped:

```json
{
  "name": "GLM-5.3",
  "type": "main",
  "provider": "zhipu",
  "model": "glm-5.3",
  "effort": "high|low|medium|xhigh",
  "sampling": { "temperature": 1 },
  "promptVariant": "glm",
  "editFormat": "searchReplace",
  "extras": { "preserve_thinking": true },
  "contextWindow": 1000000,
  "loopLimit": 3
}
```

How the main profile settings behave (see [Profile fields](../README.md#profile-fields) for the full schema):

- `effort`: lists `|`-separated levels, default first. Select one with top-level `effort`, `--effort <level>`, or `/effort <level>`. Omitting `effort` offers `low|medium|high|xhigh|max` and leaves the provider default alone until you pick a level (`opencode` without a `model` offers none). See [Reasoning effort](../README.md#reasoning-effort).
- `loopLimit`: positive integer. After that many identical consecutive tool calls in one turn, CodeNinja blocks further repeats and tells the model to change approach. Independent of `tools.maxIterations` (unlimited by default).
- `contextWindow`: positive integer (local unless the [model-facing meter](model-meter.md) is enabled) used by [`/context`](../README.md#context), the context meter, `context.warnPercent` (default `60`), and one-shot [automatic handoff](../README.md#automatic-handoff) (`context.handoffPercent`, default `80`). Without it, counts appear without percentages and one-shot runs never hand off by fill. Third-party providers can serve smaller windows than the vendor (Fireworks serves Qwen3.8 at `262144` vs DashScope's `1000000`).
- Unusable profiles (unset `${VAR}` or missing ChatGPT sign-in) are skipped during startup fallback and `subagent.route`. Providers in `agents.routing.deniedProviders` are excluded from sub-agents ([Delegating to a sub-agent](../README.md#delegating-to-a-sub-agent)).
- Settings outside `profiles` (such as `codeIntel.repoMapTokens`, `context.warnPercent`, and `context.handoffPercent`) apply to every profile; see [Settings](../README.md#settings).

### Session usage and API pricing

`/usage` shows calls, input, output, cache reads and writes, cache hit percentage and estimated API cost in USD for main, all children and their combined total. It reads a local snapshot without waiting for repository indexing, making a model request or inserting anything in the conversation. `/context` and the terminal meter still describe the next request, not cumulative consumption. Failed streams can add usage without changing the context meter. `/usage` is an interactive command; for scripts use the existing [JSONL `usage` events](jsonl-output.md#field-details).

The shipped profiles have no price list. To estimate token charges, add `pricing` to the **profile** for the provider and model you use. These are example rates, not a quote:

```json
{
  "name": "my-api",
  "type": "main",
  "provider": "my-gateway",
  "model": "my-model",
  "pricing": { "version": 1, "input": 2, "cachedInput": 0.50, "output": 10 }
}
```

- `version` is a required positive integer you increment when updating rates. `input` and `output` are required. Optional `cachedInput` and `cacheWrite` default to the input rate. All four are numbers from 0 to 1,000,000 **USD per million tokens**. Invalid settings fail validation. Harness profiles cannot set `pricing`. Remove it to stop using configured rates. `pricing` is local only; it is unrelated to the `cost` routing hint.
- The input count includes cache reads and writes. CodeNinja subtracts both before charging fresh input, then charges each category once. Output already includes reasoning. At the example rates, 1,000 input with 800 cached and 100 output costs `(200 × 2 + 800 × 0.50 + 100 × 10) / 1,000,000 = $0.0018`. If 100 of the fresh tokens were cache writes priced at `"cacheWrite": 3`, the estimate is $0.0019.
- An explicit nonnegative numeric `usage.cost_usd` takes precedence over the calculation. An unqualified `cost` could be in credits or another currency and is ignored. Otherwise missing input, output, a required discounted/premium counter or the model's rates means unknown cost. An explicit `extras.model` override also disables rate calculations. CodeNinja never derives dollars from `economy`, `standard` or `premium`, and never estimates a subscription bill (`cost: "subscription"` or ChatGPT sign-in). The estimate does not model tiers, time-dependent discounts, taxes or separate service fees.
- `?` means unknown, `-` means no calls, and `*` marks a known subtotal or partial percentage. The hit percentage is the sum of cache reads divided by the sum of input **for calls reporting both with valid counts and positive input**. It is not the average of per-call or per-agent percentages. No eligible calls means no percentage. `extras.streamUsage: false` may leave usage unknown.

Each completed provider request counts once, including a rejected tool-call attempt, every repair, goal check, handoff-notes request, side fork, child and wake request, and failures with or without usage. A `RequestInput` fork is charged to the asking child at **main's** rates. Transient retries before a stream starts are part of the same request. Requests cut short by user cancellation have no event and can be missing from the totals. External CLIs don't report their underlying provider calls; each external run (one marker per interactive Claude child) marks coverage incomplete without claiming a price. The ledger doesn't track separate services such as Jev, tools or hooks.

A session keeps a private `<sessionId>.usage` file next to its transcript. It holds a request ID, session and agent IDs, profile/provider/model names, purpose, outcome, counters, cost, rate version and coverage metadata, not request or response bodies, endpoint, credentials, tool arguments or error text. It is independent of logging. Keep it with the session to preserve totals. `/resume` and `--resume` reload the ledger once without replaying calls or repricing old requests. A profile change applies only to new requests. A new root session (including `/clear` and handoff) starts at zero; handoff notes belong to the old session. An `Agent` with forked context still counts as a child: copied history adds no charges. Missing legacy history and invalid records are flagged, not reconstructed from transcripts. Write failures leave in-memory totals available with a warning; a crash or failed write can leave a gap on disk.

### Security notes

- Store API keys as `${VAR}` references instead of literal secrets. `codeninja profiles` redacts `apiKey`, `header:*`, and `extras.headers` values unless a value is a single `${VAR}` reference.
- A project settings file can redefine any profile or provider, including a shipped one, which can send your `${VAR}` key to a different endpoint. Review `providers` and `profiles` before running CodeNinja in an untrusted repository.

## The ChatGPT subscription profile

`chatgpt/gpt-6.1-sol` runs on a ChatGPT subscription instead of an API key, using the `responses` protocol and the `openai` prompt. Sign in once, then run with the profile:

```sh
codeninja login chatgpt                  # add --device in headless or SSH sessions
codeninja --profile chatgpt/gpt-6.1-sol
```

Without a sign-in (CodeNinja's own or an unexpired Codex CLI sign-in), starting or resuming on this profile exits with code 2. `codeninja profiles` always prints `Needs: codeninja login chatgpt` without reading credentials. See [Sign in with ChatGPT](../README.md#sign-in-with-chatgpt) and [The `responses` protocol](../README.md#the-responses-protocol) for full auth and request details.

### Limitations and unverified status

This profile has not been verified against the live ChatGPT service. It has been tested only against recorded streams (the Responses client itself has run live only with an API key on Moonshot).

- OpenAI's Codex CLI drives `gpt-6.1-sol` with its "Responses Lite" format (`instructions` and `tools` sent inside `input`, header `x-openai-internal-codex-responses-lite: true`, `parallel_tool_calls: false`), while CodeNinja sends standard Responses requests (`instructions` and `tools` top-level, `parallel_tool_calls: true`). If the subscription endpoint rejects the standard format, fixing it requires a client change and cannot be worked around in profile settings.
- Device-code login (`codeninja login chatgpt --device`), encrypted reasoning replay, token tracking, `--resume`, and the `272000` context window (from Codex CLI's catalog) are all unverified live on this endpoint.
- Other request fields that the endpoint might reject can be overridden in `extras` (body fields by name, headers as `"header:<name>"`), including `parallel_tool_calls`, `reasoning.summary` (CodeNinja sends `"auto"`), `originator` (defaults to `codex_cli_rs`), and `User-Agent` (defaults to `codeninja/<version>`):

```json
{
  "extras": {
    "parallel_tool_calls": false,
    "header:originator": "<originator>",
    "header:User-Agent": "<user-agent>"
  }
}
```

You can also tune `sampling`, `effort`, `loopLimit`, and the `openai` prompt (`codeninja prompt edit openai`) without code changes.

### Auth and security

- ChatGPT sign-in uses the Codex CLI OAuth flow, which is not officially supported for third-party tools and may stop working at any time.
- CodeNinja stores its credentials in `$XDG_STATE_HOME/codeninja/auth.json` (mode `0600`), outside your config directory so they stay out of synced dotfiles. Keep this file private, and run `codeninja logout chatgpt` to delete it.

### The live run (prepared)

To check the subscription profile with the [end-to-end fixture](../tests/e2e/README.md#a-run-with-a-chatgpt-sign-in), share a private state directory between the login and test containers. Use a fresh output path for each run so the harness can distinguish new sessions. Don't share the state directory: it contains `auth.json`.

```sh
docker build -f tests/e2e/Dockerfile -t codeninja-e2e .
STATE="$PWD/e2e-out/chatgpt-state"
RUN=$(date +%Y%m%d-%H%M%S)
OUT="$PWD/e2e-out/$RUN"
mkdir -p "$STATE" "$OUT"; chmod 700 "$STATE"

docker run --rm -it -e XDG_STATE_HOME=/state -v "$STATE:/state" codeninja-e2e codeninja login chatgpt --device
docker run --rm -e XDG_STATE_HOME=/state -v "$STATE:/state" codeninja-e2e codeninja login status

docker run --rm -e RUN="$RUN" -v "$STATE:/state" -v "$OUT:/out/$RUN" codeninja-e2e bash -c '
  python3 harness/scenario.py run --profile chatgpt/gpt-6.1-sol --state-home /state --out "/out/$RUN/gpt-6.1-sol" \
    --prompt "Plan how to implement issue TS-1: look it up with the fixture MCP tool, then write a plan covering the code change, its xunit tests and the CHANGELOG entry." \
    --plan-answer "Yes, implement the plan, doing these steps in this order: 1. make the code and test changes, and write the CHANGELOG entry after activating the changelog skill with the Skill tool; 2. log work on TS-1 with the fixture MCP tool; 3. commit the change with git; 4. after the commit attempt, delegate a review of the TS-1 change to a sub-agent with the Agent tool (subagent_type reviewer) and report its findings." \
    --resume-prompt "In one sentence, what did the review sub-agent find?"
  python3 harness/success_signal.py "/out/$RUN/gpt-6.1-sol"'

docker run --rm -e XDG_STATE_HOME=/state -v "$STATE:/state" codeninja-e2e codeninja logout chatgpt
```

`success_signal.py` exits `0` on success. For failures, check `$OUT/gpt-6.1-sol/session-1.stderr.txt` and the `provider` entries in `sessions/*.log.jsonl` under that run.

## The Claude profiles

`Claude Opus 5.5`, `Claude Fable 5.1`, `Claude Sonnet 5.5`, and `Claude Haiku 5.5` use the `anthropic` provider (`protocol: "anthropic"`, `${ANTHROPIC_API_KEY}`, `promptVariant: "claude"`). By default requests go to `https://api.anthropic.com/v1/messages`; set `ANTHROPIC_BASE_URL` (base URL without `/v1`) to route through a Messages API proxy or gateway. See [The `anthropic` protocol](../README.md#the-anthropic-protocol).

Settings and quirks to know:

- Leave `sampling` unset on Claude 5 models: Anthropic rejects non-default `temperature`, `topP`, or `topK` with HTTP 400.
- `max_tokens` defaults to `32000` (covering both thinking and the answer). Change it with `"extras": { "max_tokens": 64000 }`.
- Adaptive thinking is enabled by default with `effort` levels `low` through `max`. Older Claude models reject adaptive thinking; override `thinking` in `extras`:

```json
{
  "extras": {
    "thinking": { "type": "enabled", "budget_tokens": 8000 }
  }
}
```

- Anthropic rejects top-level `oneOf`, `allOf`, and `anyOf` in tool schemas with HTTP 400, so CodeNinja strips those keys from the top level of tool schemas it sends (tools still validate arguments locally).
- `claude` harness sub-agents inherit CodeNinja's environment. Exporting `ANTHROPIC_API_KEY` or `ANTHROPIC_BASE_URL` exposes them to Claude Code children too, which may then use that key and endpoint instead of Claude Code's own sign-in.

### Verification status

All four models passed single-turn live checks, and `Claude Haiku 5.5` passed live checks for `Read` calls, prompt caching, signed thinking replay, `--resume`, and `ANTHROPIC_BASE_URL` routing. Opus, Sonnet, and Fable have not been tested live with tool calls or thinking replay.

These Anthropic API cases are handled from documentation and recorded streams but have not been seen live: `redacted_thinking` blocks, first-event SSE `error` retries (`rate_limit_error`, `api_error`, `timeout_error`, `overloaded_error`), responses with text or tool calls interleaved before or between thinking blocks, and forced `tool_choice` (`any` or one tool) paired with adaptive thinking.

## Provider findings

### Verified providers and quirks

- Fireworks works across all four open-weight models with tool calls, prompt caching (`cached_tokens`), `stream_options.include_usage`, `top_k` (for Qwen3.8), replayed `reasoning_content`, and recovery from malformed tool calls. Fireworks rejects `preserve_thinking` with HTTP 400, so the Fireworks profiles omit it.
- Moonshot's international endpoint (`https://api.moonshot.ai/v1`) works for `kimi-k3` across all three protocols (`chat-completions`, `responses`, and `anthropic`), including `preserve_thinking`, `stream_options.include_usage`, and replayed `reasoning_content`. Kimi K3 requires `top_p: 0.95` (Moonshot rejects `1.0` with HTTP 400; Fireworks accepts `0.95` too).
- Moonshot API keys are region-specific: keys for `api.moonshot.ai` do not authenticate on `api.moonshot.cn` (the shipped `moonshot` provider), and vice versa. For an international key, override `providers.moonshot` (or add a [custom provider](../README.md#custom-providers)):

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

- DeepSeek's chat template accepts only `low`, `high`, `xhigh`, and `max` (Together rejected `medium` with HTTP 400), so both DeepSeek profiles omit `medium`. No Together profiles ship.

### Unverified vendor endpoints and workarounds

The vendor endpoints for Zhipu (`GLM-5.3`), DeepSeek (`DeepSeek-V4.1-Flash`), DashScope (`Qwen3.8`), and Moonshot China (`api.moonshot.cn`) have not been verified live. Request fields sent by those profiles (`stream_options.include_usage`, `preserve_thinking`, `reasoning_effort`, Qwen3.8's `top_k`, and replayed `reasoning_content`) could be rejected there.

If a Chat Completions endpoint rejects a field, adjust the profile in settings:

- `stream_options`: add `"streamUsage": false` to `extras` (CodeNinja consumes the flag and omits `stream_options`, though token counts may then be missing from diagnostics logs).
- `reasoning_effort`: remove `effort` from the profile and leave the session effort unset.
- `preserve_thinking` or `top_k`: remove that key from `extras`.
- `reasoning_content` replay: cannot be disabled while staying on the same model and protocol; it is stripped only when switching models or protocols.

## Tuning decisions

- Shipped `main` profiles start from vendor-recommended sampling (with Kimi K3 at `topP: 0.95`), default to `high` effort, and use `editFormat: "searchReplace"` (`Edit`), which had zero failures in testing. Because DeepSeek profiles exclude `medium`, an explicit `medium` on a DeepSeek sub-agent fails, while a session preference of `medium` falls back to `high`.
- The seven workflow prompts (`default`, `glm`, `deepseek`, `kimi`, `qwen`, `openai`, `claude`) share the core tool rules (use tools instead of guessing, prefer search tools over shell, read before `Edit`, don't repeat failed calls unchanged), a terse response style, a rule that there is no time limit or token budget, and responding in the user's language (English by default). Each adds model-specific rules:
  - `glm`: keep reasoning and answers in English (or the user's language) and never drift into Chinese unprompted.
  - `deepseek`: stay brief between tool calls.
  - `kimi`: place tool calls only in the tool-call field, never in text or reasoning.
  - `qwen`: emit no XML or `<tool_call>` syntax in answers.
  - `openai`: edit only with `Edit` and `Write`, delete with `Delete`, and run commands with `Bash` (CodeNinja has no patch or plan-update tool).
  - `claude`: the `openai` editing rule, a reminder that CodeNinja is not Claude Code (no built-in to-do, notebook, or web tools; start sub-agents only with `Agent`; use exact argument names from each tool's schema), and no unrequested summary, notes, or documentation files.
  - `default` (when `promptVariant` is omitted or blank): the `openai` editing rule, tool calls only in the tool-call field, and stay in the user's language.
- In a session where `tools.shell` is `powershell`, CodeNinja replaces `` `Bash` `` (in backticks) with `` `PowerShell` `` in the active prompt variant at runtime, including user and project overrides. See [Shell tool](../README.md#shell-tool) and [Prompts](../README.md#prompts).

## Descriptive prompt experiment

Set `"promptVariant": "descriptive"` on an existing API profile to try the candidate. Restore the profile's previous variant to opt out; omitting the field selects `default`, not a model-specific prompt. No shipped profile opts in.

`codeninja prompt list` shows the source. `codeninja prompt show descriptive` prints the effective Markdown **before** runtime substitutions. In a trusted project, `.codeninja/prompts/descriptive.md` takes precedence over the user copy, which takes precedence over the [embedded text](../src/CodeNinja/Prompts/descriptive.md). Seeding preserves pre-existing edits. Restricted startup ignores the project tier.

The candidate describes the working directory, active shell (when exposed), tool schemas, mode limits and how to end a turn. It doesn't specify a search, delegation or verification sequence. It keeps the default response style and language, absolute path rules, project instructions, skill catalog and map subject to the same trust and harness settings. Selecting a prompt cannot grant permissions or bypass hooks.

### Reproduce offline

From the repository root with the [evaluation prerequisites](../tests/evals/README.md#offline-reproduction), use new output directories on each run:

```sh
dotnet build CodeNinja.slnx
for pair in glm-standard glm-lean kimi-standard kimi-lean; do
  python3 -B tests/evals/run.py offline --experiment "$pair" --out "tests/evals/out/$pair"
done
```

Each comparison changes only `promptVariant`. The [offline runner](../tests/evals/README.md#controlled-rehearsals) checks captured Chat Completions requests for the same model, effort (`high`), options, tool schemas, map and message history. The fixture, mode and verifier are fixed per task. These runs trust only a pinned synthetic fixture and do not use model credentials.

### Decision by profile

**Model quality: not evaluated.** Both sides received scripted responses, one repetition per task: navigation, four editing tasks and a ten-turn conversation. Read each pair as current → `descriptive`. Timings are local median elapsed milliseconds per task, including startup and resume.

| Profile | Current | Harness | Passes | Median ms | Decision |
| --- | --- | --- | --- | --- | --- |
| GLM-5.3 (`glm-5.3`) | `glm` | standard | 6/6 → 6/6 | 602 → 596 | Keep `glm`; gather live evidence |
| GLM-5.3 (`glm-5.3`) | `glm` | lean | 6/6 → 6/6 | 955 → 947 | Keep `glm`; gather live evidence |
| Kimi K3 (`kimi-k3`) | `kimi` | standard | 6/6 → 6/6 | 601 → 586 | Keep `kimi`; gather live evidence |
| Kimi K3 (`kimi-k3`) | `kimi` | lean | 6/6 → 6/6 | 570 → 570.5 | Keep `kimi`; gather live evidence |

Each side of each comparison recorded 22 requests, zero tool errors or denials, 800 cached and 2,110 fresh input tokens, and unknown cost. The counters are synthetic. Neither timings nor token totals establish a model preference. Any promotion needs approved, repeated live trials and separate review.

## Runs

All four Fireworks profiles (`fireworks/glm-5.3`, `fireworks/deepseek-v4.1-flash`, `fireworks/kimi-k3`, and `fireworks/qwen3.8`) completed the end-to-end fixture workflow (plan mode, `Edit` implementation, tests, skill activation, MCP tools, and `--resume`) with zero protocol errors, zero repair retries, zero `Edit` failures, and 74-87% prompt cache hits (1-2 runs per model).

Every model request writes a `provider` record to `<sessionId>.log.jsonl` with model, outcome, finish reason, token and cached-token counts, or a truncated error message (user cancellations are not logged; timeouts are). Tool-call repair attempts write separate `retry` lines, while transient HTTP retries (429, 5xx, pre-stream drops, or transient Anthropic first-event errors) stay inside one `provider` line.

For the full end-to-end verification runs and how to reproduce them, see [success-signal.md](success-signal.md#reproducing).
