# Paired outcome evaluations

These trials grade the final workspace or answer. The separate [success signal](../../docs/success-signal.md) still checks a particular interactive workflow. A scripted pass here validates the experiment setup, **not model quality**.

## Offline reproduction

Use a POSIX host, Python 3.11+ with SQLite, and the usual CodeNinja prerequisites (including `git`, Bash and `rg` 15+). Run from the checkout root after a Debug build (`dotnet build CodeNinja.slnx`; build/restore is separate). No Python packages, provider credentials or user settings are needed.

```sh
python3 -B tests/evals/run.py offline --out tests/evals/out/demo
python3 -B tests/evals/run.py compare tests/evals/out/demo/results.json
python3 -B -m unittest discover -s tests/evals -v
```

The first command runs **six baseline/candidate pairs** using the same scripted loopback chat-completions server protocol, not a remote provider. It prints a Markdown comparison and writes `results.json` and `comparison.md` under a **new** directory. Use a fresh name on rerun. `compare` reconstructs the table without launching CodeNinja. Supply multiple result files only to combine disjoint slots or complementary sides; it does not silently deduplicate trials.

To reproduce a subset, repeat the same model, effort, binary, pair file, task revisions, timeout and repetition count:

```sh
python3 -B tests/evals/run.py offline --pair tests/evals/pair.json \
  --task bug-fix --task navigation --task long-conversation --repeat 2 \
  --timeout 120 --out tests/evals/out/repeat
```

`--codeninja PATH` selects a built executable instead of `src/CodeNinja/bin/Debug/net11.0/CodeNinja`. It is a path, not a shell command. The process tests run against the Debug build in `tests/run-all.sh`, even with `--no-tool`. Every turn (including resume) passes [`--restricted`](../../docs/security.md), so the binary must support restricted startup. Edit tasks still permit built-in file edits; trials do not grant project trust or enable shell commands. Repetitions are numbered from 1, each baseline immediately followed by its candidate. The timeout is per CLI turn, in seconds.

## What runs

[`tasks.json`](tasks.json) version 1 applies `fixtureRevision` and `cleanup: discard` to every task. Each entry supplies the ordered prompts, mode, exact permitted relative paths and verifier. `inventory-v1` is deliberately small:

| Task | Independent check |
|---|---|
| `bug-fix` | Items exactly at their reorder threshold are included. |
| `feature` | Department totals account for units and prices. |
| `refactor` | The grouped query removes `UNION` and preserves filtering, sums and ordering. |
| `navigation` | The final answer identifies the covering index and file. |
| `failing-test` | The supplied failing stock test is fixed without touching the test. Hidden cases include zero balances. |
| `long-conversation` | Ten turns retain an index, batch code, corrections and reservation balances. Only this trial's session is resumed. |

[`checks.py`](checks.py) lives outside the writable copy. It compares ordered query results against independent expected rows on populated, singleton and empty in-memory databases, using the original schema. It accepts a bounded, read-only SQL statement, not an executable test from the project. It checks final text or parsed JSON for the answer tasks. Workspace snapshots include ignored and untracked paths, file types, modes and contents. Unauthorized final changes fail even after exit 0. No particular tool or number of tool calls is required. [`scripts.py`](scripts.py) supplies offline responses only; it is not an answer key for the verifier.

Every trial gets a new temporary tree for project, home, generated settings, XDG state, session files, requests and CLI output. The runner reuses the [e2e harness](../e2e/harness/) workspace copier, fake server and JSONL parser. It constructs a clean environment with an absolute-entry `PATH`, local tool runtime and explicit `CODENINJA_PROJECT_ROOT`; it does not forward developer homes, keys, proxies or Git configuration. No Git commit or resume from another trial is needed. Temporary data is discarded on exit, timeout and handled interruption. A hard kill may leave a private OS temp directory, never reused. Only reduced results are checkpointed after each trial. Keep private experiment files under ignored `tests/evals/out/`.

## Changing one variable

Copy [`pair.json`](pair.json). Both sides share a `model` and a single `effort`. The example changes only `promptVariant` (`default` vs `glm`). Each side may also specify `harness` and `context` **settings objects**, so a supporting binary can compare a preset, `context.modelMeter`, or another context change with the prompt held fixed. Do not pass an actual user settings file. Endpoints, credentials, hooks, modes and separate model/effort overrides are not variant options. For example, on a binary supporting a model meter:

```json
{
  "model": "fake-model", "effort": "medium",
  "baseline":  {"promptVariant": "default", "context": {"modelMeter": false}},
  "candidate": {"promptVariant": "default", "context": {"modelMeter": true}}
}
```

The runner records requested settings, not proof that a binary implements experimental keys. Check support separately: older binaries can ignore unsupported keys. Offline trials verify the sent model and effort. Keep tool availability compatible with the scripted actions (`Read`, `Edit`, `Write`), and use a separate pair per model or experiment. The synthetic token counts do not measure real prompt lengths or cache performance.

## Reading a comparison

- Version 1 `results.json` contains `trials`. Each records the binary's `--version` (including build revision when available), fixture revision, SHA-256 task hash (manifest defaults, entry, fixture snapshot and checker source), model, effort, source, variant, repetition and configuration hash (canonical generated settings with the source replacing the ephemeral endpoint). Requested prompt variant, harness preset and meter are also recorded. Preserve the pair file and checkout revision to reproduce the scripts. A version string alone cannot identify uncommitted changes.
- `pass` and `fail` are graded outcomes. `incorrect`, `unrelated` and a completed CLI `error` (`turn`) fail the trial. Timeouts and interruptions are `canceled`; setup, invalid CLI evidence, exhausted fake responses (`script`), configuration or verifier faults are `evaluator_error`. Inspect `reason` in the JSON. No prompts, model output, command output, raw errors or request bodies are included. See the [mixed example](fixtures/mixed.md) and its [input](fixtures/mixed.json).
- The table shows every outcome. Pairing requires exactly one trial per side for the same task and repetition, with matching task hash, source, model and effort. Missing, duplicate, mismatched and ungraded pairs are flagged and excluded from both pass-rate denominators. Medians use graded pairs, including failures, where **both** values are known; each metric reports its own sample count.
- Elapsed milliseconds cover all CLI invocations including startup and resume, excluding setup and grading. Diagnostics supply repair retries. [One-shot JSONL](../../docs/jsonl-output.md) supplies failed tool calls, mode-gate and hook denials, and one `usage` event per reported request, including repairs and failed requests. `usage.root`, `children` and `total` are separate summaries of that single stream, not sums of duplicate logs or historical sessions. Canceled trials may have only completed turns' counters.
- Unknown token counts or prices stay `null` (`unknown` in Markdown). Fresh input is `inputTokens` minus `cachedInputTokens` and any separately reported `cacheWriteTokens`, computed per request. Inconsistent counts or missing input or cache reads leave fresh input unknown. Reasoning is not added to output. `costUsd` is a reported API estimate, never inferred from routing classes. Missing counts on one request invalidate that metric's total; root turns or children without usage make combined coverage incomplete.
- Run exit codes: `0` all passed, `1` at least one failure or incomplete pair, `2` argument/setup error, `130` handled Ctrl+C. `compare` exits `0` for complete graded pairings (even if a solution failed), `1` for incomplete comparisons and `2` for invalid input.

## Live evaluations are opt-in

No test or normal CI command runs a live evaluation. `live` requires both `--isolated` and `--proxy-port PORT`, and refuses to start when `CI`, `GITHUB_ACTIONS`, `TF_BUILD` or `GITLAB_CI` is set. Use only with operator approval in a disposable, externally isolated environment and a dedicated, authenticated gateway listening on `http://127.0.0.1:PORT/v1` inside it. The gateway must supply its own authorization upstream and enforce model, egress and spend limits; the runner sends only a placeholder key and never imports credentials. Select the approved model via a separate `--pair` file. No gateway is included.

**A private home and restricted startup are not a sandbox.** The evaluator's `--isolated` flag is an operator acknowledgment; it does not launch `codeninja isolated` or provision a container. Keep developer files, credentials, writable verifier sources and unrelated networks inaccessible. Do not use a normal developer checkout for live trials.
