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

`--codeninja PATH` selects a built executable instead of `src/CodeNinja/bin/Debug/net11.0/CodeNinja`. It is a path, not a shell command. The process tests run against the Debug build in `tests/run-all.sh`, even with `--no-tool`. Default, custom `--pair`, meter and live runs pass [`--restricted`](../../docs/security.md) on every turn, including resume. Edit mode still permits built-in file edits. The only exceptions are the fixed offline harness, prompt and archive [rehearsals](#controlled-rehearsals) on pinned synthetic fixtures. Repetitions are numbered from 1, each baseline immediately followed by its candidate. The timeout is per CLI turn, in seconds.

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

## Controlled rehearsals

Use a current Debug build and a fresh output directory for each run. These [fixed configurations](experiments.py) cannot be combined with `--pair` or used with `live`. To rerun the six standard-task comparisons from the checkout root (the [archive comparison](#archive-and-recall) has a separate task):

```sh
for name in harness glm-standard glm-lean kimi-standard kimi-lean meter; do
  out="tests/evals/out/$name"
  python3 -B tests/evals/run.py offline --experiment "$name" --out "$out" || exit 1
  python3 -B tests/evals/run.py compare "$out/results.json" | cmp - "$out/comparison.md" || exit 1
done
```

The fake provider receives real Chat Completions requests. The local `eval` profile mirrors GLM-5.3 (`glm-5.3`) or Kimi K3 (`kimi-k3`) at **high** effort, including its sampling, extras, edit format, window and loop limit. Each pair uses the same binary, model, fixture, task prompts, mode, scripted responses and verifier. `harness` holds `descriptive` fixed and changes only the preset. The four prompt comparisons hold the preset fixed and change only `promptVariant`. `meter` changes only `context.modelMeter`, with the GLM prompt and standard restricted tools.

**Trust boundary.** Restricted startup omits the repository map and narrows the schemas. The fixed offline harness, prompt and archive runs pass `--trust-project` for a disposable copy of `inventory-v1` (plus a pinned ledger for archive only). Before every invocation, including resume, the runner checks the copy against a pinned digest of the reviewed names and contents, rejecting links and unexpected files. The script guard allows only `Read`, `Edit` and `Write` on fixture SQL paths for harness/prompt runs, and only SQL `Read` and `Context` for the archive run. It rejects commands and raw streaming chunks. No project programs, hooks or shell actions are scripted, and no grant is saved. The meter comparison remains restricted. Use a trusted build, checkout, temporary directory and executable search path; these checks are not a sandbox.

**Wire checks.** Every request must carry the expected model, effort, prompt marker and tools. Each subsequent request must extend the previous message list without changing earlier messages or schemas, except for the single ledger replacement in [archive](#archive-and-recall). `controlHash` compares request bodies after normalizing the temporary root and removing only the variable: variant text for prompt pairs, tool schemas and associated tool/mode instructions for the preset pair, or runtime blocks for the meter pair. The small fixture's map fits both budgets and must match. The preset comparison retains the descriptive prompt, mode name, shared path rules and project instructions. Tool results must match the preceding assistant's call IDs in order, without interleaved messages. When enabled, one numeric meter block of at most 256 bytes must follow the complete batch. Failed checks (`reason: controls`) and mismatched hashes don't count as graded pairs. Replay checks the startup policy and configuration hashes against the fixed settings. Compare different experiments separately.

### Recorded offline results

One repetition of all six tasks, including ten resumed-history turns, per side on a macOS ARM64 Debug build (`TMPDIR=/private/tmp/`). Baseline → candidate; bytes are **total** UTF-8 request bodies, excluding HTTP headers. Elapsed times are medians across the six trials, including process startup. All six reports replayed byte-for-byte.

| Experiment | Only change | Schemas | Passed | Request bytes | Median ms |
|---|---|---:|---:|---:|---:|
| `harness` | standard → lean | 15 → 5 | 6/6 → 6/6 | 452,517 → 212,487 | 633 → 592.5 |
| `glm-standard` | glm → descriptive | 15 | 6/6 → 6/6 | 470,711 → 452,517 | 602 → 596 |
| `glm-lean` | glm → descriptive | 5 | 6/6 → 6/6 | 220,561 → 212,487 | 955 → 947 |
| `kimi-standard` | kimi → descriptive | 15 | 6/6 → 6/6 | 469,897 → 452,803 | 601 → 586 |
| `kimi-lean` | kimi → descriptive | 5 | 6/6 → 6/6 | 219,747 → 212,773 | 570 → 570.5 |
| `meter` | off → on | 4 | 6/6 → 6/6 | 165,241 → 169,747 | 467 → 464 |

**Per side in every row:** 22 requests, zero failures, tool errors, policy denials, cancellations or evaluator errors. The scripted counters report 800 cached and 2,110 fresh input tokens; cache writes and cost are unknown. All 16 opportunities to reuse the preceding message prefix passed (`prefixReuses`). The enabled meter added 4,506 bytes across 22 block appearances including history replay (`meterAppearances`), with no extra requests. `requestBytes` depends on build, schemas and temporary path length.

**Model quality, actual cache hits, latency benefits and cost impact: not evaluated.** Fixed replies cannot react to the prompt, schemas or meter. One small fixture does not test map truncation, and a loopback call cannot measure provider cache behavior. Keep defaults unchanged; see the [prompt decisions](../../docs/model-profiles.md#descriptive-prompt-experiment).

### Archive and recall

Run this fixed comparison separately on a Debug build with `context.archive` support:

```sh
out=tests/evals/out/ledger
python3 -B tests/evals/run.py offline --experiment archive --out "$out"
python3 -B tests/evals/run.py compare "$out/results.json" | cmp - "$out/comparison.md"
```

[`ledger-audit`](archive_ledger.py) uses six ask-mode turns, five resumes and the same standard GLM profile on both sides. The only setting change is `context.archive: false → true`. Both sides read a generated 1,200-row SQL ledger once, inspect two smaller files and apply a corrected reservation. The baseline uses the full result in the final request. The candidate lists results, archives the observed ledger ID, then retrieves the last 5,120 characters in two pages using `nextOffset`. The scripted answer is computed from what reaches the final request, not from the source file. An independent verifier checks the two balances; either malformed or inexact page fails the trial even when both balances happen to be right.

The comparison checks the original numbered result against the pinned ledger, permits exactly one changed tool result at the archive boundary, and requires the shorter reference to survive every later resume. `controlHash` compares the history after restoring the original result, removing only the `Context` schema and exchanges, and normalizing the temporary path. Bytes include the extra requests, schemas and tool output. The checkpoint is the request for the schema answer, immediately after archiving on the candidate. The baseline has no archive, so its before and checkpoint sizes are identical.

One macOS ARM64 Debug run (`TMPDIR=/private/tmp/`), replayed byte-for-byte:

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

`checkpointCostUsd` records the full request estimate when reported, including any cache rebuild. It does not isolate a marginal cache charge. The script exercises a cache write and fewer cached tokens at the prefix break; it supplies no price. Missing counts or prices are not inferred from bytes. This measures a smaller request and four extra round trips, **not** actual provider cache hits, cost savings or model quality. Keep archiving opt-in.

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
