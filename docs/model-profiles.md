# Model profiles

CodeNinja ships built-in profiles for four models. A profile is a model plus a provider, because serving stacks
differ in what they accept. Each model has a vendor (first-party) profile and a Fireworks profile. The model-level
tuning (sampling, `reasoningEffort`, prompt variant, `editFormat`) is defined once per model and both of its profiles
use it. The endpoint, key, model id, extras and context window are set per profile. This sharing holds for the built-in definitions
only. A settings override of, for example, `GLM-5.3` replaces that profile alone; `fireworks/glm-5.3` keeps the
built-in tuning unless it is overridden too.

Pick a profile with `--profile <name>` or `defaultProfile` (the default stays `GLM-5.3`). `codeninja profiles` lists
them. A settings file that defines a profile with the same name replaces the built-in one as a whole.

A profile holds the fields of one model on one provider. Settings outside `profiles` apply to every profile. One
example is `codeIntel.repoMapTokens`, the size of the repository map in tokens by CodeNinja's estimate (default `4096`,
`0` or less turns the map off); another is `context.warnPercent`, the fill of the profile's context window that prints
a warning (default `60`). See the [settings table](../README.md#settings) in the README.

## Profiles

Model-level tuning, shared by both profiles of a model:

| Model | Sampling | `reasoningEffort` | Prompt variant | `editFormat` |
|---|---|---|---|---|
| GLM-5.3 | temperature 1.0 | `high` | `glm` | `searchReplace` (`Edit`) |
| DeepSeek-V4.1-Flash | temperature 1.0 | `high` | `deepseek` | `searchReplace` (`Edit`) |
| Kimi K3 | temperature 1.0, top_p 0.95 | `high` | `kimi` | `searchReplace` (`Edit`) |
| Qwen3.8 | temperature 1.0, top_p 0.95, top_k 20 | `high` | `qwen` | `searchReplace` (`Edit`) |

Provider-level settings:

| Profile | Model id | Endpoint | API key | Extras | Context window |
|---|---|---|---|---|---|
| `GLM-5.3` (alias `glm-5.3`) | `glm-5.3` | `https://open.bigmodel.cn/api/paas/v4/` | `${ZHIPU_API_KEY}` | `preserve_thinking: true` | `1000000` |
| `DeepSeek-V4.1-Flash` (aliases `deepseek-v4.1-flash`, `deepseek-flash`) | `deepseek-flash` | `https://api.deepseek.com/v1` | `${DEEPSEEK_API_KEY}` | `preserve_thinking: true` | `1000000` |
| `Kimi K3` (alias `kimi-k3`) | `kimi-k3` | `https://api.moonshot.cn/v1` | `${MOONSHOT_API_KEY}` | `preserve_thinking: true` | `1048576` |
| `Qwen3.8` (alias `qwen3.8`) | `qwen3.8` | `https://dashscope.aliyuncs.com/compatible-mode/v1` | `${DASHSCOPE_API_KEY}` | `preserve_thinking: true`, `top_k: 20` | `1000000` |
| `fireworks/glm-5.3` | `accounts/fireworks/models/glm-5p3` | `https://api.fireworks.ai/inference/v1` | `${FIREWORKS_API_KEY}` | none | `1048576` |
| `fireworks/deepseek-v4.1-flash` | `accounts/fireworks/models/deepseek-v4p1-flash` | `https://api.fireworks.ai/inference/v1` | `${FIREWORKS_API_KEY}` | none | `1048576` |
| `fireworks/kimi-k3` | `accounts/fireworks/models/kimi-k3` | `https://api.fireworks.ai/inference/v1` | `${FIREWORKS_API_KEY}` | none | `1048576` |
| `fireworks/qwen3.8` | `accounts/fireworks/models/qwen3p8-2p4t-a95b` | `https://api.fireworks.ai/inference/v1` | `${FIREWORKS_API_KEY}` | `top_k: 20` | `262144` |

The context window is the profile's `contextWindow`: the model's window in tokens on that provider, a positive
integer. It is never sent; only `/context`, the context meter and its `context.warnPercent` warning use it (see
[Context](../README.md#context) in the README). It is a provider-level field because a provider can serve a model with
a smaller window than its vendor, as Fireworks does for Qwen3.8. The values come from each provider's documentation
or model API, checked on 2026-10-04:

| Profile | Source |
|---|---|
| `GLM-5.3` | Zhipu's GLM-5.3 documentation: "1M". |
| `DeepSeek-V4.1-Flash` | DeepSeek's pricing page, `deepseek-flash`: "1M". |
| `Kimi K3` | `context_length` of `kimi-k3` in `GET /v1/models` on `api.moonshot.ai`. Unverified on `api.moonshot.cn`, the built-in endpoint, which the available key cannot reach. |
| `Qwen3.8` | Model Studio's list of Qwen3.8 models: "1M". |
| `fireworks/*` | `contextLength` of each model in the Fireworks model API (`GET /v1/accounts/fireworks/models/<model>`). |

Where a provider gives the window as "1M", the value is 1,000,000, the lower of its two readings (1,048,576 is the
other), so the meter warns slightly early rather than late. A settings profile replaces the built-in one as a whole,
so an override without `contextWindow` has no window, and `/context` and the meter show counts without percentages.

A profile whose `${VAR}` does not resolve is never offered as a sub-agent route candidate, so the Fireworks profiles
stay out of the way when `FIREWORKS_API_KEY` is unset.

The Chat Completions client also reads one flag from `extras`: `streamUsage: false` stops it from sending
`stream_options: {"include_usage": true}`, for a provider that rejects that field. Flags the client reads are never
forwarded into the request body. No built-in profile sets it, but whether the vendor profiles need it is not known.
`stream_options.include_usage`, DeepSeek's `reasoning_effort: "high"` and replayed `reasoning_content` are verified
only on Fireworks, Together and Moonshot's `api.moonshot.ai` (see [Provider findings](#provider-findings)). They are
unverified on the Zhipu (`GLM-5.3`, the default), DeepSeek (`DeepSeek-V4.1-Flash`) and DashScope (`Qwen3.8`) vendor
endpoints, because no keys for them exist, and on `api.moonshot.cn`, the built-in `Kimi K3` endpoint, which was not
probed. With no keys for the Zhipu, DeepSeek and DashScope endpoints, everything else their profiles send is
unverified there too: `preserve_thinking` (every vendor profile), `reasoning_effort: "high"` (sent by every vendor
profile, not only DeepSeek's) and Qwen3.8's `top_k`. A provider that rejects one of them fails every request that
carries it, and `stream_options` and `reasoning_effort` are on every request of the profile. The flag covers only
`stream_options`. The README's [Model profiles](../README.md#model-profiles) section shows the settings for the
workaround.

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
  low/high/xhigh/max, so DeepSeek's effort is now `high` in both of its profiles. No Together profiles ship.
- Moonshot (Kimi's vendor API, probed at `https://api.moonshot.ai/v1/chat/completions` with model `kimi-k3`) returns
  HTTP 400 "invalid top_p: only 0.95 is allowed for this model" for top_p 1.0. With top_p 0.95 it streams fine: it
  accepts `stream_options.include_usage` and `preserve_thinking`, and a tool round trip that replays
  `reasoning_content` returns 200. Fireworks `kimi-k3` also accepts top_p 0.95 (a probe returned 200 with a tool call).
- The Moonshot key used for that probe authenticates on `api.moonshot.ai` but not on `api.moonshot.cn`, the built-in
  `Kimi K3` endpoint. International keys need an endpoint override in settings.

Harness runs on Fireworks (below): eight sessions with 128 model requests between them. None failed, and none was
re-requested by the repair decorator. Every assistant turn's reasoning was stored and replayed on the next request,
and no provider rejected it.

So R6 is resolved on Fireworks. Replay is accepted and used on all four models, and the provider quirks are
request-parameter rejections handled per profile. Provider rejections are now diagnosable: a non-success response
raises an error carrying the HTTP status and the first 1000 characters of the body, and each request is logged.

`InvalidToolCall` replay probe (DW-4, 2026-10-03, revision `99cbd59`, one live request per target). When repairs run
out, the repair decorator rewrites a malformed call to the reserved `InvalidToolCall {name, raw}` tool, and the
function-invoking client answers it from its additional tools. The next request replays that assistant `tool_calls`
entry and its tool result, while `tools` does not list `InvalidToolCall`. A strict provider could reject the call to
an undeclared tool.

Method: every body was CodeNinja's own serialization, not hand-built JSON. For each target, `codeninja --prompt` ran
in a throwaway repository against the offline `fake_provider.py`. It used a capture profile that copies the built-in
profile field for field and changes only the endpoint and key. The fake provider answered three times with reasoning
plus a call to the unknown tool `read_file`. With the default `providers.maxRepairs` of 2, the third attempt was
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
- Moonshot `kimi-k3` (the built-in `Kimi K3` profile): accepted (HTTP 200, `finish_reason` `tool_calls`, 2879 prompt
  tokens). The probe used `https://api.moonshot.ai/v1`, not the built-in `api.moonshot.cn`, because the available
  key authenticates only on `api.moonshot.ai`.

No request needed a resend, and every response ended with a tool call (`finish_reason` `tool_calls`). So Fireworks
(all four models) and Moonshot's `api.moonshot.ai` endpoint accept the replay, and the reserved-tool rule needs no
change for them. The built-in `Kimi K3` endpoint `api.moonshot.cn` was not probed, so it stays unverified for this
replay. The Zhipu (`GLM-5.3`), DeepSeek (`DeepSeek-V4.1-Flash`) and DashScope (`Qwen3.8`) vendor endpoints also stay
unverified, because no keys for them exist.

## Diagnostics used for tuning

Every model request writes one `provider` line to the session diagnostics log (`<sessionId>.log.jsonl`, child
sessions to their own log):

```json
{"ts":"…","session":"…","kind":"provider","model":"accounts/fireworks/models/glm-5p3","outcome":"ok","finishReason":"tool_calls","inputTokens":3652,"cachedInputTokens":3533,"outputTokens":87,"reasoningTokens":35}
```

A failed request has `outcome: "error"` and an `error` message (at most 500 characters). A request that fails after
the user cancelled is not logged; a timeout is logged as an error. Each repair attempt is its own `provider` line, and
the repair decorator adds a `retry` line for each discarded attempt. Transient HTTP retries inside the client (429 and
5xx responses, or connection failures before the first SSE event) happen within one `provider` line and are not
`retry` lines, so the retry rate counts repair re-requests only. So:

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
- The cache-hit rate was 74–87% per run on Fireworks. Between requests in one session, each request reuses almost the
  whole previous prompt. The misses are on a session's first request, on the first request after resume, and in one
  run on the first request after the plan was accepted.
- The only failing tool calls were `Read` calls with a guessed path. The model is not told the project root, and
  `Read`, `Edit`, `Write` and `Symbols` require absolute paths. In the first runs every model first tried a relative or
  invented path (`src/…`, `C:\dev\…`, `/src/…`, `/repo/…`), got `error: file_path must be an absolute path` or
  `file not found`, and then found the root itself with `pwd` or `Glob`. In the final runs only Kimi K3 avoided it.

## Tuning decisions

- **Sampling:** vendor recommendations for every model, with one change. Kimi K3's top_p moved from 1.0 to 0.95,
  because Moonshot allows only 0.95 for `kimi-k3`. The Fireworks harness runs above used 1.0. Otherwise the runs
  showed no degenerate output, no retries and no language drift, so there was no evidence for a change. Fireworks
  accepted `top_k` for Qwen3.8. All of this rests on one or two runs per model.
- **Reasoning effort:** `high` for all four. DeepSeek moved from `medium` to `high` because the model's template
  accepts only low/high/xhigh/max (Together rejects `medium`).
- **Prompt variants:** rewritten as short, strict rules (15 lines each at the time). They act through tools rather than guessing,
  call only listed tools with their exact argument names, prefer `Search`/`Grep`/`Glob`/`Symbols` over `Bash` to find
  code, read before `Edit`, keep `old_string` exact and unique, emit a call when they announce one, and do not retry
  failed or blocked calls unchanged. They also carry a language directive: respond, and write code comments, in the
  user's language, English by default. Per model:
  - GLM: keep reasoning and answers in English unless the user writes in another language; never drift into Chinese
    on your own.
  - DeepSeek: be brief between tool calls.
  - Kimi: tool calls go in the tool-call field, never inside reasoning or text.
  - Qwen: no XML or `<tool_call>` text in answers.
- **`file_path` rule, tuned from the runs:** the variants then told the model to learn the project root from a
  `Glob`/`Grep` result or `pwd` before its first path-taking call. Kimi K3's Read failures went from 2 to 0 and
  DeepSeek's from 3 to 1. GLM and Qwen still guessed (3 and 2 failures). The prompt alone does not fix this. The
  lasting fix belongs in the tools or the context: give the model the project root, or accept project-relative paths
  like `Grep`/`Glob`/`Search` do. That is recorded as deferred work.
  - **Superseded by DW-112:** the stable prefix now gives the model the project root. Directly after the variant, the
    system message says ``The project root is `<root>`. `Read`, `Edit`, `Write` and `Symbols` take an absolute
    `file_path`; for a project file, that is a path under this root. Never pass a relative path.`` The variant line
    above was removed from all four variants (now 14 lines each). The tools still require absolute paths. The run
    results above predate the change.
- **Extras:** the Fireworks profiles drop `preserve_thinking` (HTTP 400) and keep every other vendor extra. No other
  quirk flag was needed.

## Edit format

`Edit` (exact-string search/replace) stays the only edit tool for every profile. The rule: an alternative format is
built only for a model whose `Edit` calls fail in at least half of its attempts in its run, after prompt tuning. The
runs had 0 failed `Edit` calls out of 3 per model in the final runs, and 0 out of 17 in the first runs. No model is
near the threshold, but the check rests on 3 `Edit` calls per model in the final runs (one run each).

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

Each run took 1–8 minutes and about 90k–600k input tokens, most of them cached.

For the full success-signal scenario and its verifier (`success_signal.py`), see
[success-signal.md](success-signal.md#reproducing).
