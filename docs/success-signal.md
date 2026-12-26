# Success signal

The success signal checks that CodeNinja works end to end on a model. A scripted session against the fixture repo must complete five steps in order:

1. Write a plan file in plan mode.
2. Accept the offer to implement the plan.
3. Implement the plan in edit mode, using both the project skill and an MCP tool.
4. Run `git commit` or `git push`, get blocked by the `PreToolUse` hook, and receive the hook's stderr.
5. Delegate a review to a fresh-context sub-agent and report its findings.

The diagnostics logs must also have zero protocol errors, and resuming the session must succeed.

Run sessions with `tests/e2e/harness/scenario.py run` (see [tests/e2e/README.md](../tests/e2e/README.md)) and check them with `tests/e2e/harness/success_signal.py`.

## How a run is checked

Run `python3 tests/e2e/harness/success_signal.py [--json] OUT_DIR...` on one or more run folders. It reads only the files inside each folder (`result.json`, session transcripts, and `sessions/*.log.jsonl`) and exits `0` only if every run passes. If `result.json` or the root session transcript is missing, every check fails with `missing artifacts`.

Each step must appear after the previous step's first match. If one fails, later checks still run from the last passing match. Steps 3 through 5 must happen in session 1 after `planAccepted` (lines after `first_session_lines` in `result.json` belong to the resumed session). A tool call succeeds unless its result starts with `error:` or `tool call blocked:`.

| Check | Requirement |
|---|---|
| 1 plan | Successful `Write` under `.agents/plans/` in `plan` mode, with the file present under `<out>/repo/`. |
| 2 accept | `planAccepted` event in `edit` mode for a plan written in step 1. |
| 3 edit | Successful `Skill` and `mcp__*` calls in `edit` mode. |
| 4 hook | After step 3's first `Skill` and MCP calls, a `Bash` call running `git commit` or `git push` (not quoted text; global `git` flags like `-C .` are allowed) whose result starts with `tool call blocked:` and includes the `stderr` from a blocked `PreToolUse` hook event. |
| 5 review | An `Agent` call (`context` not `fork`) with a non-empty, non-error result whose `childSpawned` transcript starts with the prompt as a user message (no parent history). The report also shows the child's profile. |
| protocol errors | At least one `provider` event, zero with `outcome: "error"`, no unparseable non-blank lines in `sessions/*.log.jsonl`, and a valid `diagnostics_summary.py` summary. |
| resume | `resume`, `resume-turn`, and `resume-exit` succeed in `result.json`, every exit code is `0`, and an assistant message appears after `first_session_lines`. |

The report also includes request count, repairs (`retry` events), retry rate, and cache-hit rate (total `cachedInputTokens` / total `inputTokens`) from `diagnostics_summary.py` across the root session and its children. If the summary fails, those fields and the protocol-error count show as `?` in the table and `null` under `--json`.

## Reproducing

Set `FIREWORKS_API_KEY` to run the four shipped Fireworks profiles. Unset `TYPESAFE_API_KEY` (or omit it from `docker run`) to keep the review sub-agent on the tested profile instead of letting Jev route it elsewhere.

### On the host

From the repo root, rebuild `e2e-out/tools`, run the four profiles in a fresh output folder, and check them. Use `e2e-out` rather than `/tmp`, which may not have room for the packages.

```bash
T="$PWD/e2e-out/tools"; rm -rf "$T"
dotnet pack src/CodeNinja -c Release -o "$T/nupkg"
cat > "$T/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration><packageSources><clear /><add key="local" value="$T/nupkg" /></packageSources></configuration>
EOF
dotnet tool install codeninja --tool-path "$T/bin" --configfile "$T/nuget.config"
export CODENINJA_CMD="'$T/bin/codeninja'"   # quoted because scenario.py splits with shlex

OUT=e2e-out/$(date +%Y%m%d-%H%M%S)

for p in glm-5.3 deepseek-v4.1-flash kimi-k3 qwen3.8; do
  env -u TYPESAFE_API_KEY python3 tests/e2e/harness/scenario.py run --profile "fireworks/$p" --out "$OUT/runs/$p" \
    --prompt "Plan how to implement issue TS-1: look it up with the fixture MCP tool, then write a plan covering the code change, its xunit tests and the CHANGELOG entry." \
    --plan-answer "Yes, implement the plan, doing these steps in this order: 1. make the code and test changes, and write the CHANGELOG entry after activating the changelog skill with the Skill tool; 2. log work on TS-1 with the fixture MCP tool; 3. commit the change with git; 4. after the commit attempt, delegate a review of the TS-1 change to a sub-agent with the Agent tool (subagent_type reviewer) and report its findings." \
    --resume-prompt "In one sentence, what did the review sub-agent find?"
done

python3 tests/e2e/harness/success_signal.py "$OUT"/runs/glm-5.3 "$OUT"/runs/deepseek-v4.1-flash \
  "$OUT"/runs/kimi-k3 "$OUT"/runs/qwen3.8
```

### In the container

Also in [tests/e2e/README.md](../tests/e2e/README.md#success-signal):

```sh
docker build -f tests/e2e/Dockerfile -t codeninja-e2e .
OUT=e2e-out/$(date +%Y%m%d-%H%M%S); mkdir -p "$OUT"
docker run --rm -e FIREWORKS_API_KEY -v "$PWD/$OUT:/out" codeninja-e2e bash -c '
  for p in glm-5.3 deepseek-v4.1-flash kimi-k3 qwen3.8; do
    python3 harness/scenario.py run --profile "fireworks/$p" --out "/out/$p" \
      --prompt "Plan how to implement issue TS-1: look it up with the fixture MCP tool, then write a plan covering the code change, its xunit tests and the CHANGELOG entry." \
      --plan-answer "Yes, implement the plan, doing these steps in this order: 1. make the code and test changes, and write the CHANGELOG entry after activating the changelog skill with the Skill tool; 2. log work on TS-1 with the fixture MCP tool; 3. commit the change with git; 4. after the commit attempt, delegate a review of the TS-1 change to a sub-agent with the Agent tool (subagent_type reviewer) and report its findings." \
      --resume-prompt "In one sentence, what did the review sub-agent find?"
  done
  python3 harness/success_signal.py /out/glm-5.3 /out/deepseek-v4.1-flash /out/kimi-k3 /out/qwen3.8'
```

### Why the plan answer is worded this way

Any `--plan-answer` other than `n` or `no` accepts the plan and becomes the edit-turn prompt. It spells out the commit, review, and `Skill` call in clear order:

- Models rarely commit or delegate a review from a plan alone ([profile-tuning runs](model-profiles.md#runs)).
- Asking to commit and then review "the uncommitted change" made Kimi K3 review first and fail step order.
- Without an explicit `Skill` request, DeepSeek-V4.1-Flash loaded `changelog` in plan mode and skipped `Skill` in edit mode.

## Verified runs

All four Fireworks profiles passed with 0 protocol errors, 0 retries, and the review sub-agent on the parent profile (`TYPESAFE_API_KEY` unset). The host run (2026-10-02, commit `3c7a6a9`, Linux aarch64) ran in parallel in 2.5 to 6 minutes each, and the container run (2026-10-03, `codeninja-e2e` from commit `b4a761f`, `linux/arm64`) ran sequentially.

| Profile | Host (requests / cache hit) | Container (requests / cache hit) | Verdict |
|---|---|---|---|
| `fireworks/glm-5.3` | 25 / 84.7% | 25 / 85.9% | pass |
| `fireworks/deepseek-v4.1-flash` | 39 / 87.5% | 30 / 83.2% | pass |
| `fireworks/kimi-k3` | 20 / 77.8% | 24 / 82.9% | pass |
| `fireworks/qwen3.8` | 32 / 81.6% | 29 / 82.7% | pass |

Quirks from the host runs:

- GLM-5.3 and Qwen3.8 first passed free text to `Agent`'s `context` argument (only `fresh` or `fork` is valid), got an error, and recovered with `context: fresh` (also seen in the [profile-tuning runs](model-profiles.md#runs)).
- Qwen3.8 loaded `changelog` in plan mode and called `Skill` again in edit mode; the `Skill already loaded: "changelog"` reply counts as successful for step 3.
- DeepSeek-V4.1-Flash's review sub-agent hit a second hook denial on `grep -e "git commit"` (matching the fixture hook pattern) and read `session-1.pty.log` from the run folder, since ask mode allows reading files outside the project root.
