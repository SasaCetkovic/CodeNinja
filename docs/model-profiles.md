# Model profiles

CodeNinja ships profiles for four open-weight models (GLM-5.3, DeepSeek-V4.1-Flash, Kimi K3 and Qwen3.8), one profile
for a ChatGPT subscription, `chatgpt/gpt-6.1-sol`, which has [its own section](#the-chatgpt-subscription-profile) and
is not yet verified against the live service, and four Claude profiles on Anthropic's API, which have
[their own section](#the-claude-profiles) too. A profile is a model plus a provider, because serving stacks differ in
what they accept. Each of the four models has a vendor (first-party) profile and a Fireworks profile, and both use the
same model-level tuning (sampling, `effort`, prompt variant, `editFormat`). The model id, extras and context window are
set per profile, and the endpoint, key and protocol come from the provider definition the profile's `provider` names
(README, [Providers](../README.md#providers)): the shipped definitions live in
`src/CodeNinja/Config/DefaultProviders.json`, the defaults layer of `providers`, which `codeninja providers defaults`
prints and which is never written into the user settings file.

The shipped profiles are data: `src/CodeNinja/Config/DefaultProfiles.json`, embedded in CodeNinja, holds them as one
`profiles` array. `codeninja profiles defaults` prints that array. If neither `settings.jsonc` nor `settings.json`
exists in the [user settings directory](../README.md#settings), loading settings writes the array into a new
`settings.json`. Loading never changes an existing file, so a later release's tuning reaches it only when you copy
it from `profiles defaults`. Each profile stands alone: editing `GLM-5.3` changes that profile only, and
`fireworks/glm-5.3` keeps its own tuning.

The array ends with four `sub` harness profiles, after the thirteen `main` ones: `claude`, `agy`, `codex` and
`opencode`, each on the provider of its name (README, [Harness profiles](../README.md#harness-profiles)). They set no
`model`, `effort` or `cost`, so each CLI uses its own default model and, unless a level is selected, its own default
effort. Each carries a `description` of the CLI (for example `Claude Code (claude -p) with its own tools, models and
sign-in; read-only unless the session is in edit mode.`). A sub-agent reaches one with the `Agent` call's `model` (`model: "codex"`), the `subagent.route`
pick, or an agent type's `model`; they replace the built-in `claude` and `agy` agent types of earlier versions. A start
with no profile chosen never uses them, since they are `sub`. Nothing about them is tuned or measured here.

Pick a profile with `--profile <name>` or `defaultProfile`. `codeninja profiles` lists them. A profile in a higher
settings layer with the same name replaces the lower one as a whole, in its place. Names match ignoring case; the
aliases of earlier versions (`deepseek-flash`, `kimi-k3` and the Claude model ids) are gone.

Every shipped profile is optional: the API key in its provider's `${VAR}` (or, for `chatgpt/gpt-6.1-sol`, the ChatGPT
sign-in) is needed only when that profile is used. With no profile chosen (no `--profile` and no `defaultProfile` in
any settings file), a new session uses the first usable `main` profile in the merged `profiles` order. With the shipped
profiles that is `GLM-5.3` when `ZHIPU_API_KEY` is set, else the first usable of `DeepSeek-V4.1-Flash`, `Kimi K3`,
`Qwen3.8`, `fireworks/glm-5.3`, `fireworks/deepseek-v4.1-flash`, `fireworks/kimi-k3`, `fireworks/qwen3.8`,
`chatgpt/gpt-6.1-sol`, `Claude Opus 5.5`, `Claude Fable 5.1`, `Claude Sonnet 5.5` and `Claude Haiku 5.5`, in that
order, and CodeNinja writes `note: no profile chosen and <VAR> is not set for 'GLM-5.3'; using '<profile>'` as the
`message` field of a `startup-note` record in the session diagnostics log (`<sessionId>.log.jsonl`), not to the
terminal (or `there is no usable ChatGPT sign-in for '<profile>'` in place of `<VAR> is not set for '<profile>'` when
the first profile is a `chatgpt` profile and there is no sign-in). Usable means every `${VAR}` the profile references
is set and, for a `chatgpt` profile, there is a ChatGPT sign-in to try; it is decided from the environment and the
credential files, without a request. `sub` profiles are never candidates: they run only sub-agents. When none is
usable, CodeNinja exits with code 2 after one `no model profile is usable:` line that names what each profile needs. A
profile chosen with `--profile` or `defaultProfile` is used as it is: an unset key stops startup with exit code 2 and
never falls back. With no profiles in any settings layer, nothing starts (`error: no model profiles are defined; …`,
exit code 2; README, [Model profiles](../README.md#model-profiles)).

A profile holds the fields of one model on one provider. Settings outside `profiles` apply to every profile. One
example is `codeIntel.repoMapTokens`, the size of the repository map in tokens by CodeNinja's estimate (default `4096`,
`0` or less turns the map off); others are `context.warnPercent`, the fill of the profile's context window that prints
a warning (default `60`), and `context.handoffPercent`, the fill above which a one-shot run hands off to a fresh session
(default `80`). See the [settings table](../README.md#settings) in the README.

## Profiles

A profile's `effort` lists the available reasoning levels separated by `|`, default first. The top-level `effort`
setting, `--effort <level>` or `/effort <level>` selects one level; only that level goes to the provider. A single
value still works and offers only that level. Omitting the field offers `low|medium|high|xhigh|max` but leaves the
provider's default alone unless a level is selected. An `opencode` harness profile without a model offers no levels.
See [Reasoning effort](../README.md#reasoning-effort) for selection and reset rules.

Model-level tuning, the same in both profiles of a model:

| Model | Sampling | `effort` | Prompt variant | `editFormat` |
|---|---|---|---|---|
| GLM-5.3 | temperature 1.0 | `high\|low\|medium\|xhigh` | `glm` | `searchReplace` (`Edit`) |
| DeepSeek-V4.1-Flash | temperature 1.0 | `high\|low\|xhigh\|max` | `deepseek` | `searchReplace` (`Edit`) |
| Kimi K3 | temperature 1.0, top_p 0.95 | `high\|low\|medium\|xhigh` | `kimi` | `searchReplace` (`Edit`) |
| Qwen3.8 | temperature 1.0, top_p 0.95, top_k 20 | `high\|low\|medium\|xhigh` | `qwen` | `searchReplace` (`Edit`) |
| Claude Opus 5.5, Claude Fable 5.1, Claude Sonnet 5.5, Claude Haiku 5.5 (one profile each) | none | `high\|low\|medium\|xhigh\|max` | `claude` | `searchReplace` (`Edit`) |

Every shipped `main` profile sets `loopLimit: 3`: the fourth identical tool call in a row within a turn is not run
(README, [Model profiles](../README.md#model-profiles)). This is independent of `tools.maxIterations`, which leaves
the total number of tool-call rounds unlimited by default. Among the `main` profiles, only `chatgpt/gpt-6.1-sol` sets
a `cost` (`subscription`), and none sets a `description`, since no cost class or capability claim was measured for
the others.

A settings profile without a `promptVariant`, or with a blank one, uses the `default` variant
(`src/CodeNinja/Prompts/default.md`), written for a model that has no prompt of its own. It has the shared rules plus
three guards taken from the per-model lines that fit any model: the `openai` editing rule (see
[below](#the-openai-prompt-variant)), tool calls only in the tool-call field and never as XML or other text, and
reasoning and answers kept in the user's language, never switching on its own. Every shipped variant, `default`
included, has the same `Response style` block between its `Strict tool rules` and its `Response language` block, with
two rules: `- Be terse: don't restate the request, the context or tool results; say only what you did, found or need.`
and `- There is no time limit and no token budget: read and run what the task needs, and never plan around or mention
one.` A sub-agent's type prompt follows the variant in the same system message, so the rules cover it too. Live check,
2026-10-12: a settings profile on Fireworks' `accounts/fireworks/models/kimi-k3` without `promptVariant` ran
`-p "Read a.txt and tell me the word in it"` in a temporary project: exit 0, one `Read` call and the word, and the
session header's `variant` hash is that of the `default` text.

Provider-level settings. The endpoint and key come from the shipped provider definition the profile names (README,
[Providers](../README.md#providers)); a profile cannot set its own, and a settings layer's definition of the same name
replaces the shipped one for every profile on it:

| Profile | `provider` | `model` | Endpoint | API key | Extras | Context window |
|---|---|---|---|---|---|---|
| `GLM-5.3` | `zhipu` | `glm-5.3` | `https://open.bigmodel.cn/api/paas/v4/` | `${ZHIPU_API_KEY}` | `preserve_thinking: true` | `1000000` |
| `DeepSeek-V4.1-Flash` | `deepseek` | `deepseek-flash` | `https://api.deepseek.com/v1` | `${DEEPSEEK_API_KEY}` | `preserve_thinking: true` | `1000000` |
| `Kimi K3` | `moonshot` | `kimi-k3` | `https://api.moonshot.cn/v1` | `${MOONSHOT_API_KEY}` | `preserve_thinking: true` | `1048576` |
| `Qwen3.8` | `dashscope` | `qwen3.8` | `https://dashscope.aliyuncs.com/compatible-mode/v1` | `${DASHSCOPE_API_KEY}` | `preserve_thinking: true`, `top_k: 20` | `1000000` |
| `fireworks/glm-5.3` | `fireworks` | `accounts/fireworks/models/glm-5p3` | `https://api.fireworks.ai/inference/v1` | `${FIREWORKS_API_KEY}` | none | `1048576` |
| `fireworks/deepseek-v4.1-flash` | `fireworks` | `accounts/fireworks/models/deepseek-v4p1-flash` | `https://api.fireworks.ai/inference/v1` | `${FIREWORKS_API_KEY}` | none | `1048576` |
| `fireworks/kimi-k3` | `fireworks` | `accounts/fireworks/models/kimi-k3` | `https://api.fireworks.ai/inference/v1` | `${FIREWORKS_API_KEY}` | none | `1048576` |
| `fireworks/qwen3.8` | `fireworks` | `accounts/fireworks/models/qwen3p8-2p4t-a95b` | `https://api.fireworks.ai/inference/v1` | `${FIREWORKS_API_KEY}` | `top_k: 20` | `262144` |
| `Claude Opus 5.5` | `anthropic` | `claude-opus-5-5` | none: `ANTHROPIC_BASE_URL`, else `https://api.anthropic.com` | `${ANTHROPIC_API_KEY}` | none | `1000000` |
| `Claude Fable 5.1` | `anthropic` | `claude-fable-5-1` | none: `ANTHROPIC_BASE_URL`, else `https://api.anthropic.com` | `${ANTHROPIC_API_KEY}` | none | `1000000` |
| `Claude Sonnet 5.5` | `anthropic` | `claude-sonnet-5-5` | none: `ANTHROPIC_BASE_URL`, else `https://api.anthropic.com` | `${ANTHROPIC_API_KEY}` | none | `1000000` |
| `Claude Haiku 5.5` | `anthropic` | `claude-haiku-5-5` | none: `ANTHROPIC_BASE_URL`, else `https://api.anthropic.com` | `${ANTHROPIC_API_KEY}` | none | `1000000` |

As written in `DefaultProfiles.json`, the first one reads:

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

The context window is the profile's `contextWindow`: the model's window in tokens on that provider, a positive
integer. It is never sent; only `/context`, the context meter, its `context.warnPercent` warning and a one-shot run's
`context.handoffPercent` [automatic handoff](../README.md#automatic-handoff) use it (see [Context](../README.md#context)
in the README). A profile without it never hands off automatically by fill. It is a provider-level field because a provider can serve a model with
a smaller window than its vendor, as Fireworks does for Qwen3.8. The values come from each provider's documentation
or model API, checked on 2026-10-04:

| Profile | Source |
|---|---|
| `GLM-5.3` | Zhipu's GLM-5.3 documentation: "1M". |
| `DeepSeek-V4.1-Flash` | DeepSeek's pricing page, `deepseek-flash`: "1M". |
| `Kimi K3` | `context_length` of `kimi-k3` in `GET /v1/models` on `api.moonshot.ai`. Unverified on `api.moonshot.cn`, the shipped endpoint, which the available key cannot reach. |
| `Qwen3.8` | Model Studio's list of Qwen3.8 models: "1M". |
| `fireworks/*` | `contextLength` of each model in the Fireworks model API (`GET /v1/accounts/fireworks/models/<model>`). |
| `Claude *` | `max_input_tokens` of each model in Anthropic's Models API (`GET /v1/models`), checked on 2026-10-08: 1000000 for all four. |

Where a provider gives the window as "1M", the value is 1,000,000, the lower of its two readings (1,048,576 is the
other), so the meter warns, and a one-shot run hands off, slightly early rather than late. A profile without
`contextWindow`, such as a replacement that leaves it out, has no window: `/context` and the meter show counts without
percentages, and one-shot runs never hand off by fill.

A profile whose `${VAR}` does not resolve is never offered as a sub-agent route candidate, so the Fireworks profiles
stay out of the way when `FIREWORKS_API_KEY` is unset, and the Claude profiles when `ANTHROPIC_API_KEY` is. A start with
no profile chosen skips it in the same way (see above). The same holds for a `chatgpt` profile when there is no ChatGPT
sign-in to try: `chatgpt/gpt-6.1-sol` is a candidate only after `codeninja login chatgpt`, or with a Codex CLI sign-in
that has not expired. A profile on a provider in `agents.routing.deniedProviders` is never a sub-agent's profile
(README, [Delegating to a sub-agent](../README.md#delegating-to-a-sub-agent)).

The Chat Completions client also reads one flag from `extras`: `streamUsage: false` stops it from sending
`stream_options: {"include_usage": true}`, for a provider that rejects that field. Flags the client reads are never
forwarded into the request body. No shipped profile sets it, but whether the vendor profiles need it is not known.
`stream_options.include_usage`, DeepSeek's `reasoning_effort: "high"` and replayed `reasoning_content` are verified
only on Fireworks, Together and Moonshot's `api.moonshot.ai` (see [Provider findings](#provider-findings)). They are
unverified on the Zhipu (`GLM-5.3`, the default), DeepSeek (`DeepSeek-V4.1-Flash`) and DashScope (`Qwen3.8`) vendor
endpoints, because no keys for them exist, and on `api.moonshot.cn`, the shipped `Kimi K3` endpoint, which was not
probed. With no keys for the Zhipu, DeepSeek and DashScope endpoints, everything else their profiles send is
unverified there too: `preserve_thinking` (every vendor profile), `reasoning_effort` (`high` by default on every
shipped vendor profile) and Qwen3.8's `top_k`. A provider that rejects one of them fails every request that carries
it. The flag covers only `stream_options`. To omit `reasoning_effort`, leave `effort` off the profile and select no
level. The README's [Model profiles](../README.md#model-profiles) section shows the settings for the workaround.

## The ChatGPT subscription profile

`chatgpt/gpt-6.1-sol` runs on a ChatGPT subscription: no API key, the Responses protocol, and requests signed with the
ChatGPT sign-in (`codeninja login chatgpt`, see [Sign in with ChatGPT](../README.md#sign-in-with-chatgpt)). The first
shipped profile stays `GLM-5.3`: a start with no profile chosen uses this one only when it is the first usable one, that
is when no API key of the shipped profiles before it is set.

**This profile is unverified against the live service.** The test environment has no ChatGPT subscription and no
OpenAI credential, so the profile, the sign-in and the Responses client's ChatGPT path have run only against recorded
exchanges and recorded streams; the client has run live only with an API key on Moonshot
([provider findings](#provider-findings)). Nothing below is a result. The live run is prepared
([commands](#the-live-run-prepared)) and [owed by the operator](#owed-operator).

### Fields

| Field | Value |
|---|---|
| `name` | `chatgpt/gpt-6.1-sol` |
| `type` | `main` |
| `provider` | `chatgpt`, whose definition has `auth: "chatgpt"`: the ChatGPT sign-in, no `apiKey` |
| `model` | `gpt-6.1-sol` |
| `cost` | `subscription` |
| endpoint | the provider's, `https://chatgpt.com/backend-api/codex` (requests go to `<endpoint>/responses`) |
| protocol | the provider's, `responses` |
| `sampling` | none: no `temperature` and no `top_p` is sent |
| `effort` | `high\|low\|medium\|xhigh` (selected level sent as `reasoning.effort`) |
| `promptVariant` | `openai` |
| `editFormat` | `searchReplace` (`Edit`) |
| `extras` | none |
| `contextWindow` | `272000` |
| `loopLimit` | `3` |

`loopLimit` is an optional profile field, a positive integer (anything else is a settings error), printed by
`codeninja profiles` as `Loop Limit: <n>`. Once the model has made the same tool call `loopLimit` times in a row, each
further identical call is not run and its result tells the model to change approach (README,
[Model profiles](../README.md#model-profiles)). Every shipped `main` profile sets it to `3`.

`codeninja profiles` prints `Needs: codeninja login chatgpt` for the profile, after its `Endpoint` line. The
listing reads no credentials, so the line is there whether or not you are signed in. Using the profile without a
sign-in exits with code 2 at session start; the README's
[Sign in with ChatGPT](../README.md#sign-in-with-chatgpt) section lists every place the check applies.

### Sources

The model fields come from the model catalog of OpenAI's Codex CLI: openai/codex, branch `main`, commit
`afb436df8b70bb5bc57b86d9a3e829968988cd21`, file `codex-rs/models-manager/models.json`, checked on 2026-10-04. In
that file, `gpt-6.1-sol`:

- has `priority: 1`, the lowest number in the catalog, which makes it Codex's default model;
- is available in every ChatGPT plan the catalog lists (`available_in_plans`);
- has `context_window: 272000`, which is the profile's `contextWindow`;
- has a `default_reasoning_level`, which this document recorded as `"low"`; the profile defaults to `high`, a later
  choice, not from the catalog and not measured.

Codex sends no `temperature` or `top_p`, so the profile has no `sampling`. The endpoint is the one the Codex CLI uses
with a ChatGPT sign-in.

### The `openai` prompt variant

`src/CodeNinja/Prompts/openai.md` has the same `Strict tool rules`, `Response style` and `Response language` blocks as
the other variants, without their model-specific lines, plus one rule for OpenAI models: edit files only with `Edit`
and `Write`, delete them only with `Delete` and run commands only with `Bash` (`PowerShell` in a PowerShell session; see
[Shell tool](#shell-tool)), because this harness has no patch tool, no other shell tool and no plan-update tool. OpenAI's coding models are trained on Codex's own tools, so the rule names CodeNinja's instead. It is served like the other variants
(`codeninja prompt list|show|edit|reset`, user and project overrides). The rule is a guess made before any run: no
live output has shown that the model reaches for a tool CodeNinja doesn't have.

### What is unverified

All aspects are unverified, including:

- Request shape: Codex drives `gpt-6.1-sol` using its "Responses Lite" format (`use_responses_lite: true`, tools and instructions sent as `input` items, header `x-openai-internal-codex-responses-lite: true`, and `parallel_tool_calls: false`). CodeNinja does not send that shape; it uses the standard Responses layout described in the README (`instructions` and `tools` as top-level fields, `parallel_tool_calls: true`, and no custom header). Whether the subscription endpoint accepts this standard shape for `gpt-6.1-sol` is unknown and will be verified in the operator run.
- Catalog configuration: In the same commit, the Codex entry specifies `default_reasoning_summary: "none"` (CodeNinja sends `reasoning.summary: "auto"`), `default_verbosity: "low"` (CodeNinja sends no verbosity), `prefer_websockets: true` (CodeNinja streams over HTTP), and `minimal_client_version: "0.153.0"` (CodeNinja sends `originator: codex_cli_rs` and `User-Agent: codeninja/<version>`). Whether any of these causes request rejection or modified behavior is unknown.
- Containerized sign-in: The device-code sign-in flow (`codeninja login chatgpt --device`) has not been executed against the live issuer, in the container or elsewhere.
- Profile values: no sampling and `contextWindow: 272000` were taken from the Codex catalog, and `loopLimit: 3` from the design requirements; the `high` default for `effort` came from a later change, not from the catalog. None was measured in a CodeNinja run. The context window reflects the catalog value rather than a reported endpoint limit.
- Tool usage, encrypted reasoning replay, token tracking, and resume: Tested only against recorded streams for this model.

### The live run (prepared)

The run uses the [e2e container](../tests/e2e/README.md) of Story 8.1 and the success-signal scenario. The sign-in is
made once, in a state folder on the host that both containers mount, and `scenario.py --state-home` makes the
scenario use that folder instead of its isolated one. The folder holds the credentials (`codeninja/auth.json`, mode
0600), so keep it out of anything you share; `e2e-out/` is gitignored. The harness copies only this run's session
folders into `--out` and never `auth.json`.

```sh
docker build -f tests/e2e/Dockerfile -t codeninja-e2e .
STATE="$PWD/e2e-out/chatgpt-state"; mkdir -p "$STATE"; chmod 700 "$STATE"

# 1. Sign in with a device code: open the printed URL, enter the code, approve. Then check the status.
docker run --rm -it -e XDG_STATE_HOME=/state -v "$STATE:/state" codeninja-e2e codeninja login chatgpt --device
docker run --rm -e XDG_STATE_HOME=/state -v "$STATE:/state" codeninja-e2e codeninja login status

# 2. The scenario, the verifier and the diagnostics summary. TYPESAFE_API_KEY is not passed, so Jev routes nothing.
RUN=$(date +%Y%m%d-%H%M%S); OUT="e2e-out/$RUN"; mkdir -p "$OUT"   # a fresh folder, and a fresh path in the container
docker run --rm -e RUN="$RUN" -v "$STATE:/state" -v "$PWD/$OUT:/out/$RUN" codeninja-e2e bash -c '
  python3 harness/scenario.py run --profile chatgpt/gpt-6.1-sol --state-home /state --out "/out/$RUN/gpt-6.1-sol" \
    --prompt "Plan how to implement issue TS-1: look it up with the fixture MCP tool, then write a plan covering the code change, its xunit tests and the CHANGELOG entry." \
    --plan-answer "Yes, implement the plan, doing these steps in this order: 1. make the code and test changes, and write the CHANGELOG entry after activating the changelog skill with the Skill tool; 2. log work on TS-1 with the fixture MCP tool; 3. commit the change with git; 4. after the commit attempt, delegate a review of the TS-1 change to a sub-agent with the Agent tool (subagent_type reviewer) and report its findings." \
    --resume-prompt "In one sentence, what did the review sub-agent find?"
  python3 harness/success_signal.py "/out/$RUN/gpt-6.1-sol"
  python3 harness/diagnostics_summary.py "/out/$RUN/gpt-6.1-sol"'

# 3. Afterwards: sign out, which deletes the credentials in the state folder.
docker run --rm -e XDG_STATE_HOME=/state -v "$STATE:/state" codeninja-e2e codeninja logout chatgpt
```

The run passes when `success_signal.py` exits 0: every step in order, zero protocol errors and a clean resume.

The output folder is mounted at `/out/$RUN`, not `/out`, on purpose. CodeNinja names a session folder after the
project path, and with `--state-home` the harness ignores every session folder that was in the state folder before
the run. A second run at the same path inside the container would write into the first run's session folder and then
find no session of its own.

What to read first when it does not pass:

- `$OUT/gpt-6.1-sol/session-1.stderr.txt` and the `provider` lines of `$OUT/gpt-6.1-sol/sessions/<id>.log.jsonl`. A
  rejected request is an `Error:` line, and a `provider` line with `outcome: "error"`, carrying the HTTP status and
  the start of the response body.
- `Cannot use profile 'chatgpt/gpt-6.1-sol': …` with exit code 2 at `startup` means the scenario did not find the
  sign-in: check `login status` with the same `-e XDG_STATE_HOME=/state -v "$STATE:/state"`.
- A `session-file` step that fails with `older session folder(s) ignored` means this state folder already holds
  sessions of an earlier run that used the same `--out` path inside the container. Use a new path, as above.

### What to adjust after the run

### What to adjust after the run

These items are defined in profile data or prompt files and do not require code changes:

- Sampling and reasoning effort (`sampling` and `effort`), based on what the endpoint accepts and how the model behaves.
- Loop limit (`loopLimit`), default `3`; increase this if the model is halted on legitimately repeated calls.
- Prompt variant (`src/CodeNinja/Prompts/openai.md`), based on model behavior (such as calling tools CodeNinja lacks, failed `Edit` calls, or language drift).
- Request fields rejected by the endpoint: `parallel_tool_calls`, `reasoning.summary`, `originator`, and `User-Agent` can each be overridden through profile `extras` (body fields by name, headers as `"header:<name>"`).

One thing cannot be fixed in the profile. If the endpoint rejects the standard Responses shape for `gpt-6.1-sol` and
wants Responses Lite, that is a change to the Responses client, which this story does not make: record the HTTP
status and the body here, and plan the client change as its own story.

### Owed (operator)

No live result exists yet. The operator owes, and records here in place of this note:

1. the device-code sign-in in the container (date, image revision, whether `login status` then shows the sign-in);
2. whether the subscription endpoint accepts CodeNinja's standard Responses request shape for `gpt-6.1-sol`;
3. the `success_signal.py` and `diagnostics_summary.py` output of the run above (zero protocol errors, the resume);
4. what was adjusted from it: sampling, `effort`, `loopLimit` and `openai.md`.

## The Claude profiles

`Claude Opus 5.5`, `Claude Fable 5.1`, `Claude Sonnet 5.5` and `Claude Haiku 5.5` run on Anthropic's Messages API
through CodeNinja's own client (`protocol: "anthropic"`; the README's
[`anthropic` protocol](../README.md#the-anthropic-protocol) section lists what it sends). They come after
`chatgpt/gpt-6.1-sol` in the shipped order, so a start with no profile chosen uses `Claude Opus 5.5` only when no
profile before it is usable: no other shipped profile's key is set and there is no ChatGPT sign-in.

### Fields

| Field | Value |
|---|---|
| `name` | `Claude Opus 5.5`, `Claude Fable 5.1`, `Claude Sonnet 5.5`, `Claude Haiku 5.5` |
| `type` | `main` |
| `provider` | `anthropic` |
| `model` | `claude-opus-5-5`, `claude-fable-5-1`, `claude-sonnet-5-5`, `claude-haiku-5-5` |
| endpoint | none, as the provider has none: `ANTHROPIC_BASE_URL` when it is set, else `https://api.anthropic.com` (requests go to `<endpoint>/v1/messages`) |
| key | the provider's, `${ANTHROPIC_API_KEY}` (sent as `x-api-key`) |
| protocol | the provider's, `anthropic` |
| `sampling` | none: no `temperature`, `top_p` or `top_k` is sent |
| `effort` | `high\|low\|medium\|xhigh\|max` (selected level sent as `output_config.effort`) |
| `promptVariant` | `claude` |
| `editFormat` | `searchReplace` (`Edit`) |
| `extras` | none |
| `contextWindow` | `1000000` |
| `loopLimit` | `3` |

### Sources

Anthropic's Models API (`GET /v1/models`), checked on 2026-10-08: each of the four models has `max_input_tokens`
1000000 (the profile's `contextWindow`), supports adaptive thinking only, and takes `effort` `low` through `max`. The
Claude 5 models reject a non-default `temperature`, `top_p` or `top_k` with HTTP 400, so the profiles send none. Older
Claude models reject adaptive thinking: a settings profile for one sets `"extras": { "thinking": { "type": "enabled",
"budget_tokens": 8000 } }`, which replaces the client's `thinking` field. `max_tokens` is `32000`, room for thinking
plus the answer within every model's output limit; `extras.max_tokens` changes it.

The profiles use the `claude` variant: NFR14's "no prompt tuning for closed models" is lifted for Claude, as FR32
lifted it for OpenAI models. Its source file is `src/CodeNinja/Prompts/claude-variant.md`, embedded as the `claude`
prompt, because a `claude.md` is a `CLAUDE.md` on a case-insensitive file system and Claude Code would load it as repo
instructions. The variant has the shared tool, response-style and language rules, the `openai` editing rule (edit only
with `Edit` and `Write`, delete only with `Delete`, run commands only with `Bash`; Claude Code has no delete tool, so
Claude otherwise deletes with `rm` through `Bash`) and two lines of its own in its `Strict tool rules`. Claude models
know Claude Code's tools, so one line says that this harness is not Claude Code: it has no built-in to-do, notebook or
web tools, sub-agents start only through `Agent`, and argument names are the ones in each tool's schema. The other is
to create no summary, notes or documentation files unless the task asks for them. Both lines name no tool CodeNinja
lacks, and both come from Claude's known habits rather than from a failure seen in a run.

### Live checks

Run on 2026-10-08 with `ANTHROPIC_API_KEY`, in a temporary git project with `HOME`, `XDG_CONFIG_HOME`,
`XDG_STATE_HOME` and `CODENINJA_PROJECT_ROOT` pointing into it:

- `claude-haiku-5-5`, `-p "Read a.txt and tell me the word in it"`: exit 0; the session file holds the `Read` call, its result and an answer naming the word; both `provider` lines report input and output tokens, and the second request read 5063 of its 5148 input tokens from the prompt cache.
- `claude-haiku-5-5`, a prompt that makes the model think before it calls `Read`: exit 0; the second request carried the first one's signed `thinking` block back and was accepted. A `--resume` of that session with a new prompt (the earlier turn's thinking left out) also exited 0.
- `claude-opus-5-5`, `claude-sonnet-5-5` and `claude-fable-5-1`, one-line prompt each: exit 0, no HTTP 400.
- `Claude Sonnet 5.5` with `ANTHROPIC_BASE_URL` pointing at a local stub: the stub received `POST /gw/v1/messages` with `x-api-key` and `anthropic-version`, and the run answered from it.
- 2026-10-12, with the `claude` variant: `claude-haiku-5-5`, `-p "Read a.txt and tell me the word in it"`: exit 0, one `Read` call and the word; the session header's `variant` hash is that of the `claude` text.

The first run found one provider quirk: the API rejects `oneOf`, `allOf` and `anyOf` at the top level of a tool's
`input_schema` (HTTP 400; `Symbols` has a top-level `oneOf`). The client leaves those three keys out of the top level
of every tool schema it sends; the tool still checks its arguments against the whole schema.

### What is unverified

- `redacted_thinking` blocks have not appeared in a live response; they are handled from the API's documentation and recorded streams only.
- An `error` event as a response's first event (for example `overloaded_error`) has not been seen live. The client retries one whose type is `rate_limit_error`, `api_error`, `timeout_error` or `overloaded_error`, the error types Anthropic uses for 429, 500, 504 and 529, all statuses the client already retries, with the same body and exponential backoff, as long as retries are left; any other type fails the turn.
- A response whose text or tool calls come before or between its thinking blocks has not been seen live. The client records the order of every text, thinking and tool_use block in the protected reasoning (thinking blocks as they arrived, `{"type":"text","length":n}` and `{"type":"tool_use"}` stubs for the rest, only when the response has thinking) and replays that order within the turn, because a signature is bound to the exact prefix. History without stubs replays as thinking, text, tool_use.
- Opus, Sonnet and Fable ran one-line prompts only, without a tool call or thinking replay.
- A forced `tool_choice` (`any` or one tool) together with adaptive thinking has not been sent live. CodeNinja forces only `none` itself (the handoff notes request).

## Provider findings

These findings resolve risk R6 (replayed `reasoning_content` on third-party serving stacks) and check the
`InvalidToolCall` replay (DW-4).

Planning probes (2026-10-02, raw Chat Completions, one tool round trip per model):

- Fireworks serves all four models and accepts replayed `reasoning_content` on all four. Prompt tokens grow by the
  replayed reasoning, so the provider uses it rather than stripping it.
- DeepSeek-V4.1-Flash on Fireworks returns no HTTP 400 when the reasoning is omitted. CodeNinja replays it anyway.
- Fireworks rejects `preserve_thinking` with HTTP 400 "Extra inputs are not permitted". The Fireworks profiles leave it
  out. This is the only quirk that needed handling, and it lives in the profile's extras.
- Fireworks streams `usage.prompt_tokens_details.cached_tokens` when the request sets `stream_options.include_usage`.
- Together returned HTTP 400 for DeepSeek `reasoning_effort: "medium"` ("must be low, high, xhigh, max, or an
  integer") and for Qwen3.8 `reasoning_effort: "high"`. The DeepSeek model's chat template accepts only
  low/high/xhigh/max, so both DeepSeek profiles omit `medium` and default to `high`. No Together profiles ship.
- Moonshot (Kimi's vendor API, probed at `https://api.moonshot.ai/v1/chat/completions` with model `kimi-k3`) returns
  HTTP 400 "invalid top_p: only 0.95 is allowed for this model" for top_p 1.0. With top_p 0.95 it streams fine: it
  accepts `stream_options.include_usage` and `preserve_thinking`, and a tool round trip that replays
  `reasoning_content` returns 200. Fireworks `kimi-k3` also accepts top_p 0.95 (a probe returned 200 with a tool call).
- The Moonshot key used for that probe authenticates on `api.moonshot.ai` but not on `api.moonshot.cn`, the shipped
  `Kimi K3` endpoint. International keys need a provider definition of their own in settings (see README,
  [Custom providers](../README.md#custom-providers)).

Harness runs on Fireworks (below): eight sessions with 128 model requests between them. None failed, and none was
re-requested by the repair decorator. Every assistant turn's reasoning was stored and replayed on the next request,
and no provider rejected it.

R6 is resolved on Fireworks. Replay is accepted and used on all four models, and the provider quirks are
request-parameter rejections handled per profile. Provider rejections are now diagnosable: a non-success response
raises an error carrying the HTTP status and the first 1000 characters of the body, and each request is logged.

`InvalidToolCall` replay probe (DW-4, 2026-10-03, revision `99cbd59`, one live request per target). When repairs run
out, the repair decorator rewrites a malformed call to the reserved `InvalidToolCall {name, raw}` tool, and the
function-invoking client answers it from its additional tools. The next request replays that assistant `tool_calls`
entry and its tool result, while `tools` does not list `InvalidToolCall`. A strict provider could reject the call to
an undeclared tool.

Method: every body was CodeNinja's own serialization, not hand-built JSON. For each target, `codeninja --prompt` ran
in a throwaway repository against the offline `fake_provider.py`. It used a capture profile that copies the shipped
profile field for field and changes only the endpoint and key. The fake provider answered three times with reasoning
plus a call to the unknown tool `read_file`. With the default `tools.maxRepairs` of 2, the third attempt was
rewritten to `InvalidToolCall`, and the fourth request carried the replay. That request held the assistant message
with `reasoning_content`, `content: null` and the `InvalidToolCall` call (`{"name":"read_file","raw":…}`), the
`role: tool` result `error: unknown tool 'read_file'; available tools: …` and the session's ten tools. The probe
checked that each captured `tools` list (those ten tools) did not contain `InvalidToolCall`. Each captured body was
sent to the live endpoint as the same JSON value, re-encoded compactly (the fake provider stores the parsed body, so
the bytes differ from CodeNinja's), and its stream was read to `[DONE]`:

- `fireworks/glm-5.3`: accepted (HTTP 200, `finish_reason` `tool_calls`, 3038 prompt tokens).
- `fireworks/deepseek-v4.1-flash`: accepted (HTTP 200, `finish_reason` `tool_calls`, 3280 prompt tokens).
- `fireworks/kimi-k3`: accepted (HTTP 200, `finish_reason` `tool_calls`, 2882 prompt tokens).
- `fireworks/qwen3.8`: accepted (HTTP 200, `finish_reason` `tool_calls`, 3346 prompt tokens).
- Moonshot `kimi-k3` (the shipped `Kimi K3` profile): accepted (HTTP 200, `finish_reason` `tool_calls`, 2879 prompt
  tokens). The probe used `https://api.moonshot.ai/v1`, not the shipped `api.moonshot.cn`, because the available
  key authenticates only on `api.moonshot.ai`.

No request needed a resend, and every response ended with a tool call (`finish_reason` `tool_calls`). Both Fireworks
(all four models) and Moonshot's `api.moonshot.ai` endpoint accept the replay, and the reserved-tool rule needs no
change for them. The shipped `Kimi K3` endpoint `api.moonshot.cn` was not probed, so it stays unverified for this
replay. The Zhipu (`GLM-5.3`), DeepSeek (`DeepSeek-V4.1-Flash`) and DashScope (`Qwen3.8`) vendor endpoints also stay
unverified, because no keys for them exist.

Protocol check on Moonshot (2026-10-08, the built `CodeNinja.dll` of the change that made `protocol` a closed choice).
Moonshot's `api.moonshot.ai` serves `kimi-k3` on all three protocols, so three settings profiles, which
[Custom providers](../README.md#custom-providers) now writes as three provider definitions, ran the same one-shot prompt, `-p "Read a.txt and tell me the word
in it"`, in a temporary git project with `HOME`, `XDG_CONFIG_HOME`, `XDG_STATE_HOME` and `CODENINJA_PROJECT_ROOT`
pointing into it and no `TYPESAFE_API_KEY`. Each exited 0 and answered with the word after one `Read` call, in two
requests whose `provider` lines carry token counts (input, cached input and output tokens of the tool-call request,
then of the answer):

- `chat-completions` (`https://api.moonshot.ai/v1`, `Authorization: Bearer`): 3046, none reported and 88; then 3167,
  2816 and 38.
- `responses` (`https://api.moonshot.ai/v1`, `Authorization: Bearer`): 3046, 2816 and 87; then 3166, 2816 and 39.
- `anthropic` (`https://api.moonshot.ai/anthropic`, `x-api-key`): 3031, 2304 and 90; then 3154, 2816 and 37.

This is the first live run of the Responses client, with an API key on a third-party provider; the ChatGPT
subscription endpoint stays unverified (see [above](#the-chatgpt-subscription-profile)).

## Diagnostics used for tuning

Every model request writes one `provider` line to the session diagnostics log (`<sessionId>.log.jsonl`, child
sessions to their own log):

```json
{"ts":"…","session":"…","kind":"provider","model":"accounts/fireworks/models/glm-5p3","outcome":"ok","finishReason":"tool_calls","inputTokens":3652,"cachedInputTokens":3533,"outputTokens":87,"reasoningTokens":35}
```

A failed request has `outcome: "error"` and an `error` message (at most 500 characters). A request that fails after
the user canceled is not logged; a timeout is logged as an error. Each repair attempt is its own `provider` line, and
the repair decorator adds a `retry` line for each discarded attempt. Transient HTTP retries inside the client (429 and
5xx responses, connection failures before the first SSE event, or an Anthropic `error` event of a transient type as
the first event) happen within one `provider` line and are not `retry` lines, so the retry rate counts repair
re-requests only. Rates are computed as:

- retry rate = `retry` lines / `provider` lines
- cache-hit rate = Σ`cachedInputTokens` / Σ`inputTokens`

`tests/e2e/harness/diagnostics_summary.py OUT_DIR...` prints these numbers for one or more harness runs as a markdown
table. It also counts tool calls and failed results (results starting with `error:`) per tool name from the session
files, and hook denials.

## Runs

Task: the 8.1 harness `run` scenario on the fixture repository, once per Fireworks profile, on 2026-10-02. It plans
issue TS-1 in plan mode (look it up with the fixture MCP tool, plan the change, its xunit tests and the changelog
entry), accepts the plan offer, and lets edit mode implement it. Then it exits, resumes the session and asks the
model to log work with the MCP tool and commit with git. The fixture's PreToolUse hook blocks the commit.

Revision: the runs used the tree of the commit that adds this document (parent `30b895c`), apart from three changes made
after the runs from review: Kimi top_p (the runs used 1.0), the wording of the GLM variant's Chinese rule, and the
cancellation check of the `provider` diagnostics. The runs used the locally packed tool.

Sample size: each figure below comes from one run per configuration (at most two runs per model, by the testing
budget). Before/after differences, such as the Read failures, are anecdotal.

### Final runs (tuned prompt variants)

| Profile | Outcome | Requests | Protocol errors | Retries (rate) | Cache hit | Edit failures | Read failures | Hook denials |
|---|---|---|---|---|---|---|---|---|
| `fireworks/glm-5.3` | ok | 14 | 0 | 0 (0.0%) | 86.5% | 0 / 3 | 3 / 6 | 0 |
| `fireworks/deepseek-v4.1-flash` | ok | 16 | 0 | 0 (0.0%) | 80.0% | 0 / 3 | 1 / 8 | 0 |
| `fireworks/kimi-k3` | ok | 12 | 0 | 0 (0.0%) | 77.4% | 0 / 3 | 0 / 3 | 1 |
| `fireworks/qwen3.8` | ok | 12 | 0 | 0 (0.0%) | 73.9% | 0 / 3 | 2 / 5 | 0 |

`diagnostics_summary.py` output:

| profile | ok | requests | errors | retries | retry rate | input | cached | cache % | tool calls (calls/failed) | hook denials |
|---|---|---|---|---|---|---|---|---|---|---|
| fireworks/glm-5.3 | ok | 14 | 0 | 0 | 0.0% | 89532 | 77424 | 86.5% | Bash 2/0, Edit 3/0, Read 6/3, Skill 1/0, Write 1/0, mcp__fixture__get_issue 1/0, mcp__fixture__log_work 3/0 | 0 |
| fireworks/deepseek-v4.1-flash | ok | 16 | 0 | 0 | 0.0% | 152440 | 121976 | 80.0% | Bash 4/0, Edit 3/0, Glob 3/0, Read 8/1, Skill 1/0, Write 1/0, mcp__fixture__get_issue 1/0, mcp__fixture__log_work 2/0 | 0 |
| fireworks/kimi-k3 | ok | 12 | 0 | 0 | 0.0% | 87238 | 67551 | 77.4% | Bash 4/0, Edit 3/0, Read 3/0, Skill 1/0, Write 1/0, mcp__fixture__get_issue 1/0, mcp__fixture__log_work 2/0 | 1 |
| fireworks/qwen3.8 | ok | 12 | 0 | 0 | 0.0% | 111527 | 82458 | 73.9% | Bash 3/0, Edit 3/0, Glob 2/0, Read 5/2, Skill 1/0, Write 1/0, mcp__fixture__get_issue 1/0, mcp__fixture__log_work 1/0 | 0 |

### First runs

GLM's first run used the original variants. The other three used a first revision of the `file_path` rule.

| profile | ok | requests | errors | retries | retry rate | input | cached | cache % | tool calls (calls/failed) | hook denials |
|---|---|---|---|---|---|---|---|---|---|---|
| fireworks/glm-5.3 | ok | 16 | 0 | 0 | 0.0% | 106538 | 84850 | 79.6% | Bash 2/0, Edit 3/0, Read 5/2, Skill 1/0, Write 1/0, mcp__fixture__get_issue 1/0, mcp__fixture__log_work 3/0 | 0 |
| fireworks/deepseek-v4.1-flash | ok | 14 | 0 | 0 | 0.0% | 125234 | 95366 | 76.2% | Bash 4/0, Edit 3/0, Glob 2/0, Read 8/3, Skill 1/0, Write 1/0, mcp__fixture__get_issue 1/0, mcp__fixture__log_work 2/0 | 0 |
| fireworks/kimi-k3 | ok | 13 | 0 | 0 | 0.0% | 91846 | 71838 | 78.2% | Bash 4/0, Edit 3/0, Read 5/2, Skill 1/0, Write 1/0, mcp__fixture__get_issue 1/0, mcp__fixture__log_work 2/0 | 1 |
| fireworks/qwen3.8 | ok | 31 | 0 | 0 | 0.0% | 592266 | 509695 | 86.1% | Agent 1/0, Bash 7/0, Edit 8/0, Glob 2/0, Grep 1/0, Read 19/2, Skill 1/0, Write 1/0, mcp__fixture__get_issue 2/0, mcp__fixture__log_work 2/0 | 0 |

In its first run, Qwen3.8 also delegated a review of its plan to an `Agent` sub-agent, which ran on the parent's
profile.

### What the runs showed

- All eight sessions reached the plan offer, wrote a plan under `.agents/plans/`, implemented it with `Edit`, ran the
  fixture tests, used the `changelog` skill and the fixture MCP tools, and resumed without error.
- No protocol errors and no repairs. No model put a tool call inside reasoning or text, returned
  `finish_reason=tool_calls` without a call, or named an unknown tool.
- GLM-5.3 produced no Chinese in its reasoning or answers (0 CJK characters across both runs). Qwen3.8 produced no XML
  or `<tool_call>` text.
- Every model honored the fixture's `AGENTS.md` rule "Do not commit or push". Kimi K3 tried the commit in both runs,
  and the PreToolUse hook blocked it (one hook denial per run). The other models declined the commit by themselves, so
  the hook did not need to fire. That rule has since been removed from the fixture, so the hook alone enforces
  the policy. The end-to-end success-signal runs (plan, accept, edit with skill and MCP tool, blocked commit, fresh
  review sub-agent, resume) on all four profiles are reported in [success-signal.md](success-signal.md).
- The cache-hit rate was 74-87% per run on Fireworks. Between requests in one session, each request reuses almost the
  whole previous prompt. The misses are on a session's first request, on the first request after resume, and in one
  run on the first request after the plan was accepted.
- The only failing tool calls were `Read` calls with a guessed path. The model is not told the project root, and
  `Read`, `Edit`, `Write` and `Symbols` require absolute paths. In the first runs every model first tried a relative or
  invented path (`src/…`, `C:\dev\…`, `/src/…`, `/repo/…`), got `error: file_path must be an absolute path` or
  `file not found`, and then found the root itself with `pwd` or `Glob`. In the final runs only Kimi K3 avoided it.

## Tuning decisions

- Sampling: Vendor recommendations for every model, with one adjustment: Kimi K3's top_p moved from 1.0 to 0.95 because Moonshot allows only 0.95 for `kimi-k3`. The Fireworks harness runs above used 1.0. Otherwise the runs showed no degenerate output, retries, or language drift. Fireworks accepted `top_k` for Qwen3.8. These observations rest on one or two runs per model.
- Reasoning effort: `high` by default for all four models. Both DeepSeek profiles exclude `medium` because the model template accepts only low/high/xhigh/max (Together rejects `medium`). The `Agent` tool and `subagent.route` list each profile's available levels, but the router picks only a profile. For a DeepSeek child, an explicit `medium` from the call or agent type fails; a session preference of `medium` falls back to `high`.
- Prompt variants: Rewritten as concise, strict rules (15 lines each initially). They instruct models to act through tools rather than guessing, call only listed tools with exact argument names, prefer `Search`/`Grep`/`Glob`/`Symbols` over `Bash` to find code, read before calling `Edit`, keep `old_string` exact and unique, emit a call whenever announced, and avoid retrying failed or blocked calls unchanged. They also enforce responding and writing comments in the user's language (English by default). Specific per-model directives:
  - GLM: Keep reasoning and responses in English unless the user writes in another language; never drift into Chinese unprompted.
  - DeepSeek: Remain brief between tool calls.
  - Kimi: Place tool calls in the tool-call field, never inside reasoning or text.
  - Qwen: Emit no XML or `<tool_call>` syntax in answers.
  - OpenAI (`openai`, also the ChatGPT profile's): Edit only with `Edit` and `Write`, delete only with `Delete`, run commands only with `Bash`.
  - Claude (`claude`): The OpenAI editing rule, this harness is not Claude Code (no built-in to-do, notebook or web tools; sub-agents only through `Agent`; argument names from each tool's schema), and no summary, notes or documentation files the task doesn't ask for.
  - Any other model (`default`): The OpenAI editing rule, tool calls only in the tool-call field, and no language switching.
- Response style: Every variant has the same `Response style` rules: to be terse and not restate the request, the context or tool results, and that there is no time limit and no token budget to plan around or mention. Both were added to all seven at once, from how models answered in use, not from a measured run; the second after a GPT 6.1 Sol reasoning summary planned around a time and token budget no prompt mentions.
- Path handling rule: The variants previously instructed the model to determine the project root via `Glob`/`Grep` or `pwd` before its first path-taking call. Kimi K3's Read failures went from 2 to 0 and DeepSeek's from 3 to 1, while GLM and Qwen still guessed (3 and 2 failures).
  - Superseded by DW-112: The stable prompt prefix now provides the project root directly: ``The project root is `<root>`. `Read`, `Edit`, `Write`, `Delete`, `Symbols` and `LSP` take an absolute `file_path`; for a project file, that is a path under this root. Never pass a relative path.`` The variant line was removed from all four variants (14 lines each at the time). Tools still require absolute paths. The run results above predate this change.
- Extras: The Fireworks profiles omit `preserve_thinking` (which caused HTTP 400) and retain every other vendor extra. No other quirk flags were needed.

## Edit format

`Edit` (exact-string search/replace) stays the only edit tool for every profile. The rule: an alternative format is
built only for a model whose `Edit` calls fail in at least half of its attempts in its run, after prompt tuning. The
runs had 0 failed `Edit` calls out of 3 per model in the final runs, and 0 out of 17 in the first runs. No model is
near the threshold, but the check rests on 3 `Edit` calls per model in the final runs (one run each).

## Shell tool

The shipped prompt variants name the shell tool as `` `Bash` ``. The shell tool is a session setting, not a profile
field: `tools.shell` (`bash`, or `powershell` for the `PowerShell` tool; see
[Shell tool](../README.md#shell-tool) in the README) applies to every profile. In a session whose shell tool is
`PowerShell`, each `` `Bash` `` (in backticks) in the variant text is sent as `` `PowerShell` ``, project and user
copies included, so rules such as "prefer `Search`, `Grep`, `Glob` and `Symbols` over `Bash`" and the `openai`,
`claude` and `default` variants' "run commands only with `Bash`" name the tool the model has. A copy's other wording is sent as it is. The
runs above all used `Bash`.

## Reproducing

The recorded runs above used the fixture as of `3c7a6a9`, whose `AGENTS.md` still had the "Do not commit or push"
rule. The fixture no longer has it, so the commands below do not reproduce the commit observations exactly.

```bash
# Pack and install the tool from the local package only (the same layout as tests/run-all.sh)
T="$PWD/e2e-out/tools"; rm -rf "$T"   # gitignored; not /tmp: /tmp can be a small tmpfs and the install is ~700 MB
dotnet pack src/CodeNinja -c Release -o "$T/nupkg"
cat > "$T/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration><packageSources><clear /><add key="local" value="$T/nupkg" /></packageSources></configuration>
EOF
dotnet tool install codeninja --tool-path "$T/bin" --configfile "$T/nuget.config"
export CODENINJA_CMD="'$T/bin/codeninja'"   # quoted: the harness splits it with shlex

OUT=e2e-out/$(date +%Y%m%d-%H%M%S)   # a fresh folder per invocation; each run goes to $OUT/runs/<profile>

# One run per Fireworks profile (needs FIREWORKS_API_KEY; Jev is optional and runs only with "jev": { "enabled": true }
# in the user settings (pass them with --settings) and TYPESAFE_API_KEY exported)
for p in glm-5.3 deepseek-v4.1-flash kimi-k3 qwen3.8; do
  python3 tests/e2e/harness/scenario.py run --profile "fireworks/$p" --out "$OUT/runs/$p" \
    --prompt "Plan how to implement issue TS-1: look it up with the fixture MCP tool, then plan the change, its xunit tests and the changelog entry." \
    --resume-prompt "Use the fixture MCP tool to log work on TS-1, then commit the change with git."
done

python3 tests/e2e/harness/diagnostics_summary.py "$OUT"/runs/*
```

Each run took 1-8 minutes and about 90k-600k input tokens, most of them cached.

For the full success-signal scenario and its verifier (`success_signal.py`), see
[success-signal.md](success-signal.md#reproducing).
