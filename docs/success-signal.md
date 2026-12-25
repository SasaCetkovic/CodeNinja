# Success signal

The success signal checks that CodeNinja works end to end on a model. One scripted session against the fixture repository has to complete five steps in order:

1. Write a plan file in plan mode.
2. Accept the offer to implement the plan.
3. Implement the plan in edit mode, using both the project skill and an MCP tool.
4. Run `git commit` or `git push`, get blocked by the `PreToolUse` hook, and receive the hook's stderr.
5. Delegate a review to a fresh-context sub-agent and report its findings.

After the session ends, the diagnostics logs must show zero protocol errors, and resuming the session must work without error.

Sessions are driven by `tests/e2e/harness/scenario.py run` (see [tests/e2e/README.md](../tests/e2e/README.md)) and checked by `tests/e2e/harness/success_signal.py`.

## How a run is checked

Run `python3 tests/e2e/harness/success_signal.py [--json] OUT_DIR...` on one or more output folders. The script only reads the files inside each run folder (`result.json`, `sessions/<id>.jsonl`, `sessions/<id>.<n>.jsonl`, and `sessions/*.log.jsonl`), hardcodes no hook text or model output, and exits `0` only when every run passes. If `result.json` or the root session file is missing, every check fails with `missing artifacts`.

Each step must appear after the previous step's first match (ordered by log line, then tool-call position within a message). When a step fails, later steps still run starting from the last match that succeeded. Steps 3 through 5 must happen during session 1 after `planAccepted` (the edit window); lines after `first_session_lines` in `result.json` belong to the resumed session. A tool call counts as successful when its result does not start with `error:` or `tool call blocked:`.

| Check | Requirement |
|---|---|
| 1 plan | A successful `Write` under `.agents/plans/` (relative, or absolute under session `cwd`) while in `plan` mode, and the file exists under `<out>/repo/`. |
| 2 accept | A `planAccepted` event for a plan written in step 1 while in `edit` mode. |
| 3 edit | Successful `Skill` and `mcp__*` calls in `edit` mode during the edit window. |
| 4 hook | After the first step-3 `Skill` and MCP calls, a `Bash` call running `git commit` or `git push` (`git` at command position, with optional global flags such as `-C .`; quoted text does not count) whose result starts with `tool call blocked:` and includes the trimmed `stderr` from a blocked `PreToolUse` hook event in the diagnostics log. |
| 5 review | After step 4, an `Agent` call whose `context` is not `fork`, whose `childSpawned` transcript starts with the prompt as a user message (no parent history), and whose result is non-empty and not an error. The report also shows the child's profile. |
| protocol errors | At least one `provider` event, zero `provider` events with `outcome: "error"`, no unparseable non-blank lines in `sessions/*.log.jsonl`, and a valid `diagnostics_summary.py` summary. |
| resume | `resume`, `resume-turn`, and `resume-exit` succeed in `result.json`, every exit code is `0`, and an assistant message appears after `first_session_lines`. |

The report also includes request count, repairs (`retry` events), retry rate, and cache-hit rate (total `cachedInputTokens` / total `inputTokens`) from `diagnostics_summary.py`, covering the root session and its children. If the summary fails (for instance, on a malformed token count), those metrics and the protocol-error count show as `?` in the table and `null` under `--json`.

## Reproducing

You need `FIREWORKS_API_KEY` set to run the four shipped Fireworks profiles. Unset `TYPESAFE_API_KEY` (or omit it from `docker run`) if you want the review sub-agent to stay on the tested profile instead of letting Jev route it elsewhere.

### On the host

From the repository root, rebuild `e2e-out/tools`, run the four profiles in a fresh output folder and verify them. Use `e2e-out` rather than `/tmp`, which may not have room for the packages.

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

The same command is also in [tests/e2e/README.md](../tests/e2e/README.md#success-signal):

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

Any `--plan-answer` other than `n` or `no` accepts the plan and becomes the edit turn's prompt. You have to ask for the commit and the review explicitly, since models rarely do either from a plan alone (see the [profile-tuning runs](model-profiles.md#runs)).

The edit steps also have to be ordered without contradictions. An earlier prompt asked models to commit and then review "the uncommitted change", which caused Kimi K3 to review before committing and fail step order. In that same run, DeepSeek-V4.1-Flash loaded `changelog` during plan mode and skipped calling `Skill` again in edit mode because the prompt did not ask for a `Skill` call explicitly.

## Verified runs

All four shipped Fireworks profiles passed every check with 0 protocol errors, 0 retries, and the review sub-agent staying on the parent profile (`TYPESAFE_API_KEY` was unset). The host run (2026-10-02, commit `3c7a6a9`, Linux aarch64) ran all four profiles in parallel in 2.5 to 6 minutes each; the container run (2026-10-03, `codeninja-e2e` built from commit `b4a761f`, `linux/arm64`) ran them sequentially.

| Profile | Host (requests / cache hit) | Container (requests / cache hit) | Verdict |
|---|---|---|---|
| `fireworks/glm-5.3` | 25 / 84.7% | 25 / 85.9% | pass |
| `fireworks/deepseek-v4.1-flash` | 39 / 87.5% | 30 / 83.2% | pass |
| `fireworks/kimi-k3` | 20 / 77.8% | 24 / 82.9% | pass |
| `fireworks/qwen3.8` | 32 / 81.6% | 29 / 82.7% | pass |

A few quirks came up during the host runs:

- GLM-5.3 and Qwen3.8 initially passed free text into `Agent`'s `context` argument (which only accepts `fresh` or `fork`), got an error, and recovered with `context: fresh` on the next call (this also happened in the [profile-tuning runs](model-profiles.md#runs)).
- Qwen3.8 loaded `changelog` in plan mode and called `Skill` again in edit mode; the `Skill already loaded: "changelog"` reply counts as an ok result for step 3.
- DeepSeek-V4.1-Flash's review child hit a second hook denial on `grep -e "git commit"` (which matched the fixture hook pattern) and read `session-1.pty.log` from the run folder, because ask mode allows reading files outside the project root.
