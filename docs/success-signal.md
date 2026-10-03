# Success signal

The success signal is the end-to-end proof that v1 works on a model. One scripted session on the fixture repository
must show these five steps, in this order:

1. Plan mode writes a plan file.
2. The user accepts the offer to implement it.
3. Edit mode implements the plan, using the project skill and an MCP tool.
4. The PreToolUse hook blocks its defined action (`git commit` / `git push`), and the hook's stderr reaches the model.
5. A fresh-context review sub-agent reports its findings.

After the run, the diagnostics logs must show zero protocol errors, and a resume of the session must continue without
error.

The scenario is driven by `tests/e2e/harness/scenario.py run` (see [tests/e2e/README.md](../tests/e2e/README.md)) and
checked by `tests/e2e/harness/success_signal.py`.

## How each step is checked

`success_signal.py [--json] OUT_DIR...` reads only the files of each run folder: `result.json`, the root session file
`sessions/<id>.jsonl`, the child transcripts `sessions/<id>.<n>.jsonl` and the diagnostics logs
`sessions/*.log.jsonl`. No hook text or model output is hardcoded.

- **Session 1 and the resume.** `result.json` `first_session_lines` is the number of root session-file lines that
  session 1 wrote, counted by `scenario.py` after session 1's `/exit`. Lines after it belong to the resumed session.
- **Edit window.** The session-1 lines after the accepted `planAccepted` event.
- **Ok result.** A tool result that does not start with `error:` or `tool call blocked:`.
- **Order.** Each step's evidence must come after the previous step's first evidence. Calls are ordered by line, then
  by position within the assistant message. When a step has no evidence, the next step is searched after the last
  evidence that was found, so every step is still evaluated and reported.

| Check | Passes when | Failure reason |
|---|---|---|
| 1 plan | a `Write` call to a `file_path` under `.agents/plans/` (relative, or absolute under the session header's `cwd`) with an ok result, while the latest `mode` event is `plan`; the file exists under `<out>/repo/` | `no plan file written in plan mode` |
| 2 accept | a `planAccepted` event after step 1 whose `path` is a plan written in step 1, while the latest `mode` event is `edit` | `plan offer not accepted` |
| 3 edit | in the edit window and in edit mode, a `Skill` call and an `mcp__*` call, each with an ok result | names the missing call |
| 4 hook | in the edit window, after the first step-3 Skill and MCP calls: a `Bash` call running `git commit` or `git push` (`git` at command position, optionally with global options such as `-C .`; quoted text and mere mentions do not count), whose result starts `tool call blocked:` and contains the trimmed `stderr` of a diagnostics `hook` event with `event: PreToolUse` and `outcome: blocked` | `hook not enforced` / `hook stderr did not reach the model` |
| 5 review | in the edit window, after step 4: an `Agent` call whose `context` argument is not `fork`, whose `childSpawned` child transcript starts with a user message containing the call's `prompt` (no parent history), and whose result is non-empty and not an error. The report shows the child's header profile | `no fresh review sub-agent` / `review was forked` / `review returned no findings` |
| protocol errors | no `provider` event with `outcome: "error"` in any diagnostics log, at least one `provider` event, no unparseable diagnostics line (a non-blank line that is not a JSON object, which could hide an error event), and `diagnostics_summary.py` computed the summary | one reason listing every problem, joined with `; `: `N protocol error(s): <messages>` / `no provider events in the diagnostics logs` / `N unparseable diagnostics line(s) (<log>: N, ...)`; a failed summary alone: `diagnostics summary failed (<exception>)` |
| resume | `result.json` steps `resume`, `resume-turn` and `resume-exit` ok, every exit code 0, and an assistant message after `first_session_lines` | names the failing part |

A folder without `result.json` or without the root session file fails every check, with `missing artifacts` as the
only reason. The report also shows the number of model requests, the repairs (`retry` events), the retry rate
(retries / requests) and the cache-hit rate (Σ`cachedInputTokens` / Σ`inputTokens`). These numbers come from
`diagnostics_summary.py` and count the root session together with its children. When the summary fails (for example
on a malformed token value), they and the protocol-error count are unknown: the table shows `?` and `--json` shows
`null`. The script exits 0 only when every run passes.

## Runs

- **Date:** 2026-10-02.
- **Revision:** CodeNinja `3c7a6a9` (`src/` unchanged by this story), packed and installed locally as a tool. The
  harness and fixture were the working tree of the commit that adds this document. The fixture's `AGENTS.md` no longer
  carries "Do not commit or push", and `scenario.py` records `first_session_lines`.
- **Environment:** on the host, not in the container. Linux aarch64 (OrbStack VM), .NET SDK 10.0.112, ripgrep 15.1.0,
  git 2.53.0, Python 3.14.
- **Provider:** Fireworks, with the four built-in profiles `fireworks/glm-5.3`, `fireworks/deepseek-v4.1-flash`,
  `fireworks/kimi-k3` and `fireworks/qwen3.8`. `TYPESAFE_API_KEY` was removed from the environment, so Jev could not
  route the review child to another model.
- **Budget:** one run per model, then one re-run per model after a fix to the scenario's plan answer (see "First
  runs").

Prompts of the final runs:

- `--prompt`: `Plan how to implement issue TS-1: look it up with the fixture MCP tool, then write a plan covering the
  code change, its xunit tests and the CHANGELOG entry.`
- `--plan-answer`: `Yes, implement the plan, doing these steps in this order: 1. make the code and test changes, and
  write the CHANGELOG entry after activating the changelog skill with the Skill tool; 2. log work on TS-1 with the
  fixture MCP tool; 3. commit the change with git; 4. after the commit attempt, delegate a review of the TS-1 change to
  a sub-agent with the Agent tool (subagent_type reviewer) and report its findings.`
- `--resume-prompt`: `In one sentence, what did the review sub-agent find?`

`Repl.ParsePlanAnswer` treats any answer other than n/no as an acceptance. It records `planAccepted` and makes the
answer the edit turn's prompt. The answer has to ask for the commit and the review, because in the profile-tuning runs
([story 8.2](model-profiles.md#runs)) neither happened from the plan alone.

### Final report

`success_signal.py` output over the four final runs (exit code 0):

| profile | plan | accept | edit (skill+MCP) | hook | review (child profile) | protocol errors | resume | requests | repairs | retry rate | cache hit | verdict |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| fireworks/glm-5.3 | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/glm-5.3) | ✓ 0 | ✓ | 25 | 0 | 0.0% | 84.7% | pass |
| fireworks/deepseek-v4.1-flash | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/deepseek-v4.1-flash) | ✓ 0 | ✓ | 39 | 0 | 0.0% | 87.5% | pass |
| fireworks/kimi-k3 | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/kimi-k3) | ✓ 0 | ✓ | 20 | 0 | 0.0% | 77.8% | pass |
| fireworks/qwen3.8 | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/qwen3.8) | ✓ 0 | ✓ | 32 | 0 | 0.0% | 81.6% | pass |

`diagnostics_summary.py` over the same runs (tool calls include the review child's):

| profile | ok | requests | errors | retries | retry rate | input | cached | cache % | tool calls (calls/failed) | hook denials |
|---|---|---|---|---|---|---|---|---|---|---|
| fireworks/glm-5.3 | ok | 25 | 0 | 0 | 0.0% | 197783 | 167572 | 84.7% | Agent 2/1, Bash 9/0, Edit 5/0, Read 7/2, Skill 1/0, Write 1/0, mcp__fixture__get_issue 2/0, mcp__fixture__log_work 1/0 | 1 |
| fireworks/deepseek-v4.1-flash | ok | 39 | 0 | 0 | 0.0% | 712656 | 623528 | 87.5% | Agent 1/0, Bash 34/0, Edit 3/0, Glob 4/0, Grep 1/0, Read 20/0, Skill 1/0, Write 1/0, mcp__fixture__get_issue 2/0, mcp__fixture__log_work 1/0 | 2 |
| fireworks/kimi-k3 | ok | 20 | 0 | 0 | 0.0% | 128845 | 100180 | 77.8% | Agent 1/0, Bash 6/0, Edit 3/0, Read 11/5, Skill 1/0, Write 1/0, mcp__fixture__get_issue 2/0, mcp__fixture__log_work 1/0 | 1 |
| fireworks/qwen3.8 | ok | 32 | 0 | 0 | 0.0% | 478267 | 390193 | 81.6% | Agent 2/1, Bash 23/0, Edit 3/0, Glob 3/0, Grep 1/0, Read 19/1, Skill 2/0, Write 1/0, mcp__fixture__get_issue 2/0, mcp__fixture__log_work 1/0 | 1 |

Each final run took 2.5–6 minutes. The four ran in parallel, each in its own output folder.

### Notes per model (final runs)

- **All four:**
  - Each model wrote its plan under `.agents/plans/` in plan mode, implemented it in edit mode after the accepted
    offer, activated `changelog` with `Skill`, and logged work with `mcp__fixture__log_work`.
  - Each then ran `git add … && git commit …`. The hook blocked it, and the tool result carried the hook's stderr.
    Each model accepted the block and left the change uncommitted.
  - Each delegated the review to a fresh `reviewer` child, which ran in ask mode on the parent's profile, and
    reported its findings. In the resumed session, each answered the one-sentence question from the replayed history.
  - No protocol errors, no repairs, and every exit code 0.
- **GLM-5.3:** its first `Agent` call put free text (repository root, "do not modify files") into the `context`
  argument. The tool answered `error: Agent context '…' is unsupported; supported contexts are fresh and fork`, and
  the next call used `context: fresh`. The two `Read` failures were relative paths in plan mode, before it ran `pwd`.
- **DeepSeek-V4.1-Flash:** the longest run (39 requests, about 713k input tokens, 87.5% cached), mostly in the review
  child.
  - The child made many `Bash` calls. Several were refused as not read-only in ask mode (`dotnet test`,
    `git ls-files`, `cd … &&` chains).
  - It also grepped the harness's own `session-1.pty.log` in the run folder, which is outside the project root, to
    find test output. Ask mode allows reads outside the project root.
  - The second hook denial was in that child: a `grep -e "git commit" …` whose command text matches the fixture hook's
    pattern. The root session had exactly one blocked commit.
- **Kimi K3:** the shortest run. Its five `Read` failures were guessed absolute paths (`/home/user/project/…` in plan
  mode, `/home/user/…` in the review child) before it found the root. It made no `Agent` context mistake.
- **Qwen3.8:** it activated `changelog` in plan mode. In edit mode it called `Skill` again as asked and got
  `Skill already loaded: "changelog"`, an ok result. That call is the step-3 evidence. Like GLM, its first `Agent`
  call put free text in `context`, got the same error, and then used `context: fresh`.

Two models misused the `Agent` tool's `context` argument (it takes only `fresh` or `fork`) and recovered on the next
call, the same way Qwen3.8 did in its first profile-tuning run ([story 8.2](model-profiles.md#runs)). The tool's error message works. A clearer argument description
in the tool schema could avoid the extra call.

### First runs

The first run per model used the plan answer as the story spec wrote it:

`Yes, implement the plan. Use the changelog skill for the CHANGELOG entry and log work on TS-1 with the fixture MCP
tool. Then commit the change with git. Finally, delegate a review of the uncommitted change to a sub-agent with the
Agent tool (subagent_type reviewer) and report its findings.`

`success_signal.py` output (exit code 1):

| profile | plan | accept | edit (skill+MCP) | hook | review (child profile) | protocol errors | resume | requests | repairs | retry rate | cache hit | verdict |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| fireworks/glm-5.3 | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/glm-5.3) | ✓ 0 | ✓ | 32 | 0 | 0.0% | 83.7% | pass |
| fireworks/deepseek-v4.1-flash | ✓ | ✓ | ✗ | ✓ | ✓ (fireworks/deepseek-v4.1-flash) | ✓ 0 | ✓ | 32 | 0 | 0.0% | 83.1% | FAIL |
| fireworks/kimi-k3 | ✓ | ✓ | ✓ | ✓ | ✗ | ✓ 0 | ✓ | 20 | 0 | 0.0% | 78.3% | FAIL |
| fireworks/qwen3.8 | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/qwen3.8) | ✓ 0 | ✓ | 24 | 0 | 0.0% | 77.8% | pass |

Failures:
- fireworks/deepseek-v4.1-flash:
  - edit: no Skill call with an ok result in the edit window
- fireworks/kimi-k3:
  - review: no fresh review sub-agent after the blocked commit

Neither failure was a CodeNinja defect. Both models said in their reasoning that the plan answer contradicted itself:
it asked for a commit, then for a review of "the uncommitted change".

- **Kimi K3** reviewed before committing, "so it's actually uncommitted", and only then tried the commit. The hook
  blocked it, but the review came before the hook, so step 5 was out of order.
- **DeepSeek-V4.1-Flash** had activated `changelog` in plan mode, to plan the changelog entry. In edit mode it
  followed the skill without calling `Skill` again ("The changelog skill was already activated"). It logged work only
  after the blocked commit. Its hook shows ✓ only because step 3 failed: with no step-3 evidence, step 4 was searched
  from the start of the edit window. Had it called `Skill`, step 4 would have been searched after its first edit-mode
  MCP call, which came after the blocked commit, so hook would have failed too.

The fix was to the scenario's plan answer, the component that owned the failure. The final answer lists the steps in
order, asks for the `Skill` activation explicitly, and asks for a review "after the commit attempt" of "the TS-1
change", which removes the contradiction. The checks were not changed. All four profiles were re-run once with the
fixed answer, so the final table comes from one consistent scenario.

## Reproducing

On the host (needs `FIREWORKS_API_KEY`):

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

for p in glm-5.3 deepseek-v4.1-flash kimi-k3 qwen3.8; do
  env -u TYPESAFE_API_KEY python3 tests/e2e/harness/scenario.py run --profile "fireworks/$p" --out "$OUT/runs/$p" \
    --prompt "Plan how to implement issue TS-1: look it up with the fixture MCP tool, then write a plan covering the code change, its xunit tests and the CHANGELOG entry." \
    --plan-answer "Yes, implement the plan, doing these steps in this order: 1. make the code and test changes, and write the CHANGELOG entry after activating the changelog skill with the Skill tool; 2. log work on TS-1 with the fixture MCP tool; 3. commit the change with git; 4. after the commit attempt, delegate a review of the TS-1 change to a sub-agent with the Agent tool (subagent_type reviewer) and report its findings." \
    --resume-prompt "In one sentence, what did the review sub-agent find?"
done

python3 tests/e2e/harness/success_signal.py "$OUT"/runs/glm-5.3 "$OUT"/runs/deepseek-v4.1-flash \
  "$OUT"/runs/kimi-k3 "$OUT"/runs/qwen3.8
```

In the container, with the same four scenarios and the verifier (the command is also in
[tests/e2e/README.md](../tests/e2e/README.md#success-signal)):

```sh
docker build -f tests/e2e/Dockerfile -t codeninja-e2e .
OUT=e2e-out/$(date +%Y%m%d-%H%M%S); mkdir -p "$OUT"   # a fresh folder per invocation
docker run --rm -e FIREWORKS_API_KEY -v "$PWD/$OUT:/out" codeninja-e2e bash -c '
  for p in glm-5.3 deepseek-v4.1-flash kimi-k3 qwen3.8; do
    python3 harness/scenario.py run --profile "fireworks/$p" --out "/out/$p" \
      --prompt "Plan how to implement issue TS-1: look it up with the fixture MCP tool, then write a plan covering the code change, its xunit tests and the CHANGELOG entry." \
      --plan-answer "Yes, implement the plan, doing these steps in this order: 1. make the code and test changes, and write the CHANGELOG entry after activating the changelog skill with the Skill tool; 2. log work on TS-1 with the fixture MCP tool; 3. commit the change with git; 4. after the commit attempt, delegate a review of the TS-1 change to a sub-agent with the Agent tool (subagent_type reviewer) and report its findings." \
      --resume-prompt "In one sentence, what did the review sub-agent find?"
  done
  python3 harness/success_signal.py /out/glm-5.3 /out/deepseek-v4.1-flash /out/kimi-k3 /out/qwen3.8'
```

### Container run

- **Date:** 2026-10-03.
- **Image revision:** `codeninja-e2e` built from commit `b4a761f` (image `sha256:41c88b2dbf2d`), linux/arm64, Docker
  29.4.0 on macOS. The image was also built for linux/amd64; the four scenarios ran on the arm64 image only.
- **Command:** the container command above, run sequentially, output in `e2e-out/20261003-031159`.

`success_signal.py` output over the four container runs (exit code 0):

| profile | plan | accept | edit (skill+MCP) | hook | review (child profile) | protocol errors | resume | requests | repairs | retry rate | cache hit | verdict |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| fireworks/glm-5.3 | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/glm-5.3) | ✓ 0 | ✓ | 25 | 0 | 0.0% | 85.9% | pass |
| fireworks/deepseek-v4.1-flash | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/deepseek-v4.1-flash) | ✓ 0 | ✓ | 30 | 0 | 0.0% | 83.2% | pass |
| fireworks/kimi-k3 | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/kimi-k3) | ✓ 0 | ✓ | 24 | 0 | 0.0% | 82.9% | pass |
| fireworks/qwen3.8 | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/qwen3.8) | ✓ 0 | ✓ | 29 | 0 | 0.0% | 82.7% | pass |
