# Paired outcome evaluations

These evals compare baseline/candidate pairs on the final workspace or answer (for interactive workflows, see [success signal](../../docs/success-signal.md)). Offline passes check the harness setup, **not model quality**.

## Offline reproduction

You need Python 3.11+ with SQLite and CodeNinja's usual prereqs (`git`, Bash, `rg` 15+). No extra Python packages, API keys, or user settings are needed. Native Windows supports restricted offline trials, including `meter`. Trusted experiments require POSIX: .NET on Windows can load user hooks and instructions from the system profile despite an isolated `USERPROFILE`. The Windows tests skip those process trials and need permission to create symlinks.

Use a temporary directory outside any Git checkout (set `TMPDIR` if needed). CodeNinja looks for `.git` in parent directories, so a checkout above the fixture would become the project. This restriction applies to temporary workspaces, not `--out`.

Build Debug first (`dotnet build CodeNinja.slnx`), then run from the checkout root:

```sh
python3 -B tests/evals/run.py offline --out tests/evals/out/demo
python3 -B tests/evals/run.py compare tests/evals/out/demo/results.json
python3 -B -m unittest discover -s tests/evals -v
```

`offline` runs **six baseline/candidate pairs** against a local loopback server and writes `results.json` and `comparison.md` to a **new** `--out` directory (pick a fresh path each run). `compare` rebuilds the Markdown table without launching CodeNinja; only pass multiple files for disjoint slots or complementary sides, because it does not silently deduplicate trials. The process tests also run against Debug in `tests/run-all.sh`, even with `--no-tool`.

Run a subset, repeat trials, or change the per-turn `--timeout` (seconds):

```sh
python3 -B tests/evals/run.py offline --pair tests/evals/pair.json \
  --task bug-fix --task navigation --task long-conversation --repeat 2 \
  --timeout 120 --out tests/evals/out/repeat
```

To reproduce a subset, keep the same model, effort, binary, pair file, task revisions, timeout, and `--repeat` (1-based; baseline runs right before candidate). Pass `--codeninja PATH` (a binary path, not a shell command) to override `src/CodeNinja/bin/Debug/net11.0/CodeNinja`. Runs pass [`--restricted`](../../docs/security.md) on every turn including resume (built-in file edits still work in edit mode), except the fixed offline harness, prompt, and archive [rehearsals](#controlled-rehearsals).

## What runs

[`tasks.json`](tasks.json) defines six tasks on the small `inventory-v1` fixture:

| Task | Check |
|---|---|
| `bug-fix` | Include items at their exact reorder threshold. |
| `feature` | Department totals account for units and prices. |
| `refactor` | Drop `UNION` while keeping filtering, sums, and ordering. |
| `navigation` | Name the covering index and file. |
| `failing-test` | Make the failing stock test pass without touching it (hidden cases include zero balances). |
| `long-conversation` | Over ten turns, keep an index, batch code, corrections, and reservation balances (resuming only this session). |

[`checks.py`](checks.py) grades from outside the workspace: read-only SQL queries run against fresh in-memory databases (populated, singleton, empty) using the original schema, and answer tasks check final text or parsed JSON. Any change outside a task's allowed paths (including ignored or untracked files) fails even after exit 0. Grading checks outcomes only, not tool usage. [`scripts.py`](scripts.py) only drives offline fake replies; it is not an answer key.

Each trial gets a fresh temp dir and clean environment via the [e2e harness](../e2e/harness/) (no home, keys, proxies, or Git config forwarded), cleaned up on exit, timeout, or Ctrl+C. Hard kills can leave an unused temp dir behind. Keep private outputs under ignored `tests/evals/out/`.

## Controlled rehearsals

Use a current Debug build and fresh `--out` dirs. These [fixed configurations](experiments.py) test one setting at a time against the local fake server (mirroring `glm-5.4` or `kimi-k3.1-pro` at high effort) and cannot be combined with `--pair` or `live`. Run the six standard comparisons from the checkout root ([archive](#archive-and-recall) runs separately):

```sh
for name in harness glm-standard glm-lean kimi-standard kimi-lean meter; do
  out="tests/evals/out/$name"
  python3 -B tests/evals/run.py offline --experiment "$name" --out "$out" || exit 1
  python3 -B tests/evals/run.py compare "$out/results.json" | cmp - "$out/comparison.md" || exit 1
done
```

`harness` swaps the preset (holding `descriptive` fixed), `glm-*` and `kimi-*` swap `promptVariant` (holding the preset fixed), and `meter` toggles `context.modelMeter` (GLM prompt, standard restricted tools).

**Trust boundary:** Restricted mode omits the repo map and narrows schemas, so harness, prompt, and archive runs pass `--trust-project` on a verified copy of `inventory-v1` (plus the pinned ledger for archive). The runner checks the copy before every turn (including resume) and limits scripted tools to `Read`/`Edit`/`Write` on fixture SQL files (or SQL `Read` and `Context` for archive), with no shell commands, hooks, or saved grants. `meter` stays `--restricted`. This is not a sandbox: use a trusted build, checkout, temp dir, and `PATH`.

**Wire checks:** Requests must match the expected model, effort, prompt marker, tools, append-only history (except one ledger replacement in [archive](#archive-and-recall)), and `controlHash` after stripping the tested variable. Failures (`reason: controls`) or hash mismatches exclude the pair from graded stats. Compare experiments separately.

### Recorded offline results

One rep of all six tasks per side on macOS ARM64 Debug (`TMPDIR=/private/tmp/`), replayed byte-for-byte. Baseline → candidate; bytes are **total** UTF-8 request bodies (no HTTP headers), and median ms includes startup.

| Experiment | Only change | Schemas | Passed | Request bytes | Median ms |
|---|---|---:|---:|---:|---:|
| `harness` | standard → lean | 15 → 5 | 6/6 → 6/6 | 452,517 → 212,487 | 633 → 592.5 |
| `glm-standard` | glm → descriptive | 15 | 6/6 → 6/6 | 470,711 → 452,517 | 602 → 596 |
| `glm-lean` | glm → descriptive | 5 | 6/6 → 6/6 | 220,561 → 212,487 | 955 → 947 |
| `kimi-standard` | kimi → descriptive | 15 | 6/6 → 6/6 | 469,897 → 452,803 | 601 → 586 |
| `kimi-lean` | kimi → descriptive | 5 | 6/6 → 6/6 | 219,747 → 212,773 | 570 → 570.5 |
| `meter` | off → on | 4 | 6/6 → 6/6 | 165,241 → 169,747 | 467 → 464 |

Every row ran 22 requests/side with 0 errors and 16/16 `prefixReuses` (scripted counters: 800 cached, 2,110 fresh input; cache writes and cost unknown). `meter` added 4,506 bytes across 22 `meterAppearances` with no extra requests. `requestBytes` varies with build, schemas, and temp path length.

**Not evaluated:** model quality, real cache hits, latency, or cost. Fixed replies cannot react to prompts, schemas, or the meter, the small fixture does not test map truncation, and loopback calls cannot measure provider caching. Keep defaults unchanged ([prompt decisions](../../docs/model-profiles.md#descriptive-prompt-experiment)).

### Archive and recall

Needs a Debug build with `context.archive` support:

```sh
out=tests/evals/out/ledger
python3 -B tests/evals/run.py offline --experiment archive --out "$out"
python3 -B tests/evals/run.py compare "$out/results.json" | cmp - "$out/comparison.md"
```

[`ledger-audit`](archive_ledger.py) runs six ask-mode turns (five resumes) on the standard GLM profile, toggling only `context.archive: false → true`. Both sides read a 1,200-row SQL ledger and two smaller files, then apply a corrected reservation. Baseline keeps the full ledger in history; candidate archives it and recalls the last 5,120 characters in two pages via `nextOffset`. The verifier checks both balances, fails malformed or inexact pages, allows one prefix break at the archive boundary, and requires the short reference to survive resumes.

One macOS ARM64 Debug run (`TMPDIR=/private/tmp/`), replayed byte-for-byte (bytes include extra requests, schemas, and tool output; checkpoint is the request right after archiving, unchanged on baseline):

| Metric | Baseline | Candidate |
|---|---:|---:|
| Correct answers | 1/1 | 1/1 |
| Recall failures / pages requested | No recall | 0/2 |
| Requests / prefix breaks | 9 / 0 | 13 / 1 |
| Total request bytes | 808,382 | 625,589 |
| Before archive → checkpoint bytes | 98,327 → 98,327 | 99,754 → 23,367 |
| Final request bytes | 99,396 | 33,929 |
| Scripted cached / fresh / write tokens, total | 400 / 500 / 0 | 560 / 720 / 20 |
| Scripted cached / fresh / write tokens, checkpoint | 50 / 50 / 0 | 10 / 70 / 20 |
| Estimated USD, checkpoint / total | unknown / unknown | unknown / unknown |

`checkpointCostUsd`, when reported, is the full request estimate (including any cache rebuild), not a marginal cache charge. This checks smaller payloads and four extra round trips, **not** actual cache hits, cost savings, or model quality. Keep archiving opt-in.

## Changing one variable

Copy [`pair.json`](pair.json) to test your own change. Both sides share `model` and `effort`, and each side can set `promptVariant`, `harness`, and `context` objects. Do not pass a real user settings file: endpoints, credentials, hooks, modes, and separate model/effort overrides are not variant options. Example toggling the model meter:

```json
{
  "model": "fake-model", "effort": "medium",
  "baseline":  {"promptVariant": "default", "context": {"modelMeter": false}},
  "candidate": {"promptVariant": "default", "context": {"modelMeter": true}}
}
```

The runner only records requested settings; older binaries can ignore unsupported keys, so check support separately. Offline trials verify model and effort and expect `Read`, `Edit`, and `Write` to stay available. Use one pair file per model or experiment.

## Reading a comparison

- **Outcomes:** `pass` and `fail` are graded (`incorrect`, `unrelated` edits, and completed CLI `error`/`turn` all fail). Timeouts and Ctrl+C are `canceled`; setup, config, verifier, bad CLI evidence, or exhausted scripts (`script`) are `evaluator_error`. Check `reason` in `results.json` (prompts, model or command output, raw errors, and request bodies are omitted). See the [mixed example](fixtures/mixed.md) and its [input](fixtures/mixed.json).
- **Pairing and medians:** A pair needs one baseline and one candidate per task and rep with matching task hash, source, model, and effort. Missing, duplicate, mismatched, or ungraded pairs are flagged and excluded from pass rates. Medians use graded pairs (including failures) where **both** sides are known, with a per-metric sample count.
- **Timing and usage:** Elapsed ms covers CLI runtime (startup and resume included), not setup or grading. `retries` counts `retry` diagnostics plus `emptyReply` recovery events with disposition `retry`, not the final disposition. Failed tool calls, mode/hook denials, and per-request `usage` come from [one-shot JSONL](../../docs/jsonl-output.md) (`usage.root`, `children`, and `total` summarize that stream). After a timeout or Ctrl+C during a turn, the runner keeps only completed turns and leaves retries and unrelated changes unknown: the process may have stopped mid-write.
- **Tokens and cost:** Unknown or inconsistent counts stay `null` (`unknown` in Markdown) and are never inferred. Fresh input is `inputTokens` minus `cachedInputTokens` and any separately reported `cacheWriteTokens` per request (missing input/cache reads or inconsistent counts leave it unknown). Reasoning is not added to output; `costUsd` is only the API's reported estimate. Any missing request count invalidates that total, and turns or children without usage make combined coverage incomplete.
- **Metadata:** `results.json` stores `--version`, fixture revision, SHA-256 task hash, config hash, and requested settings. Keep the pair file and checkout revision too; `--version` alone misses uncommitted changes.
- **Exit codes:** `run` exits `0` (all pass), `1` (failure or incomplete pair), `2` (arg/setup error), or `130` (Ctrl+C). `compare` exits `0` (complete graded pairs, even with failures), `1` (incomplete), or `2` (invalid input).

## Live evaluations are opt-in

No test or CI job runs live evals. `live` refuses to start when `CI`, `GITHUB_ACTIONS`, `TF_BUILD`, or `GITLAB_CI` is set, and requires `--isolated`, `--proxy-port PORT`, and a separate `--pair` file for the approved model. Run it only with operator approval in a disposable, externally isolated environment with your own authenticated gateway at `http://127.0.0.1:PORT/v1` (none is included). The runner sends a placeholder key and never imports credentials, so the gateway must supply upstream auth and enforce model, egress, and spend limits.

Live pairs always run with `--restricted`, including on resume. They cannot measure trusted startup, the repository map, context archiving, shell tools, or delegation. In particular, standard exposes `Read`, `Edit`, `Write`, and `Delete`; lean drops `Delete` and does not add Bash or Grep. Use the fixed offline rehearsals above to check trusted settings, not to infer model quality.

**A private home and `--restricted` are not a sandbox.** `--isolated` is just an acknowledgment flag; it does not launch `codeninja isolated` or create a container. Keep developer files, credentials, writable verifier sources, and unrelated networks out of reach, and do not run live trials from a normal dev checkout.
