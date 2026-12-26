# CodeNinja end-to-end test environment

A reproducible container, a fixture repository and a scenario harness for running CodeNinja's success signal
(plan → accept → edit with a skill, an MCP tool and a blocking hook → review sub-agent → resume) the same way
everywhere.

```
tests/e2e/
  Dockerfile               multi-stage image (pack from local source → install as a tool)
  Dockerfile.dockerignore  build-context filter used with this Dockerfile
  fixture/                 the repository every scenario runs against
  harness/scenario.py      drives codeninja through a pseudo-terminal and collects evidence
  harness/fake_provider.py scripted OpenAI-compatible SSE server for offline rehearsals
  harness/diagnostics_summary.py  per-run request/error/retry/cache/tool counts as a markdown table
  harness/success_signal.py       checks run folders for the success signal, prints the per-model report
  harness/test_*.py        offline self-tests of fixture + harness (stdlib unittest)
  harness/test_console_paste.py   real-console bracketed paste and its signal handlers through a pty (DW-202, DW-236)
```

| Harness script | Purpose |
|---|---|
| `scenario.py` | drives one session (and its resume) through a pty and collects the evidence |
| `fake_provider.py` | scripted provider for the offline tests |
| `diagnostics_summary.py` | request, protocol-error, retry, cache and tool counts per run ([model profiles](../../docs/model-profiles.md)) |
| `success_signal.py` | checks the five success-signal steps in order, protocol errors and the resume; per-model report ([success signal](../../docs/success-signal.md)) |

## Build the image

From the repository root (the build context must be the repo root):

```sh
docker build -f tests/e2e/Dockerfile -t codeninja-e2e .
```

The build needs BuildKit (the default builder since Docker 23): `Dockerfile.dockerignore` and the `# syntax=`
directive depend on it. With the legacy builder the ignore file is not applied.

The image is based on `mcr.microsoft.com/dotnet/sdk:11.0` and contains `git`, `bash`, `python3`, `jq`, `rg` 15.1.0
(downloaded per architecture, amd64 musl / arm64 gnu, SHA-256 verified) and `codeninja` installed to
`/opt/codeninja/bin` from the locally packed `.nupkg` only (the NuGet config used for the install clears every other
source). The fixture and harness live in `/opt/codeninja-e2e` (the working directory). The build fails unless the
fixture's `dotnet test` passes, `codeninja --version` runs and `scenario.py smoke` passes.

Check the prerequisites by hand:

```sh
docker run --rm codeninja-e2e sh -c 'rg --version && git --version && bash --version | head -1 && codeninja --version'
```

## Run a scenario

Pass API keys with `-e`, mount an output folder with `-v`, and give the harness a settings file with the profile to
use (it is copied to the isolated user settings, `$XDG_CONFIG_HOME/codeninja/settings.json`; `${VAR}` references are
expanded from the container environment). The copy is the user settings file, so CodeNinja does not seed the shipped
profiles next to it: its `profiles` array must hold every profile the run uses, sub-agents' included
(`codeninja profiles defaults` prints the shipped ones). The shipped provider definitions need no copy: they are the
defaults layer, and a profile names one with `provider`, or one the file defines under `providers.<name>`. The settings
file is copied into `<out>/home`, so reference keys as `${VAR}` (e.g. `"apiKey": "${FIREWORKS_API_KEY}"` in a provider
definition) rather than writing literal keys into it. Jev runs only when that
file also sets `"jev": { "enabled": true }`; passing `TYPESAFE_API_KEY` alone sends nothing to Jev:

```sh
mkdir -p e2e-out
docker run --rm \
  -e FIREWORKS_API_KEY -e TYPESAFE_API_KEY \
  -v "$PWD/e2e-out:/out" \
  -v "$PWD/my-settings.json:/settings.json:ro" \
  codeninja-e2e \
  python3 harness/scenario.py run \
    --settings /settings.json --profile my-profile \
    --out /out/run-1 \
    --prompt "Read issue TS-1 with the fixture MCP server and plan its implementation." \
    --resume-prompt "Summarize what was done in this session."
```

Subcommands and options:

| Option | Meaning |
|---|---|
| `smoke` | start the REPL, wait for the banner and the `<mode>> ` prompt (`ask> `), send `/exit`; expects exit code 0 and no `Missing prerequisite` on stderr |
| `run --prompt P` | session 1: send `P` in `--mode`, answer the plan offer, wait for the edit turn, `/exit`; session 2: `--resume <id>`, expect `Resumed session <id>`, send `--resume-prompt` (if given), `/exit` |
| `--plan-answer A` | answer to `Implement in edit mode? [Y/n or type instructions]` (default `""` = Enter = accept) |
| `--resume-prompt R` | prompt sent after resuming (optional) |
| `--codeninja CMD` | command that starts CodeNinja, split with shlex (default `$CODENINJA_CMD`, else `codeninja`) |
| `--profile NAME` | passed to codeninja as `--profile` |
| `--settings FILE` | copied to the isolated user settings |
| `--state-home DIR` | an existing XDG state folder used as `XDG_STATE_HOME` instead of the isolated one, so a sign-in made there beforehand is found (see [ChatGPT sign-in](#a-run-with-a-chatgpt-sign-in)); a missing folder is a usage error |
| `--fixture DIR` | fixture repository (default `../fixture` next to the harness) |
| `--mode ask\|plan\|edit` | mode of the first session (default `plan`) |
| `--turn-timeout S` | seconds to wait for each prompt (default 900); the startup prompt waits at least 60 |
| `--settle S` | seconds without output before a prompt counts as reached (default 2) |
| `--out DIR` | output folder, must be empty or absent (default `./e2e-out/<scenario>-<timestamp>`) |

`run` requires `--mode plan` (its `plan-offer` step needs the plan offer) and single-line `--prompt`,
`--plan-answer` and `--resume-prompt` values (a newline would submit a partial line); anything else is a usage
error. `smoke` accepts every mode.

Exit codes: `0` every step passed, `1` a step failed (later steps are skipped, artifacts are still collected), `2`
usage error.

### Isolation

Every scenario copies the fixture to `<out>/repo` (without `bin/`, `obj/`, `.git`), runs `git init` and commits it
(CodeNinja's project root is `git rev-parse --show-toplevel`). `HOME`, `XDG_STATE_HOME` and `XDG_CONFIG_HOME` point
into `<out>/home`, so host user settings, skills and hooks never take part. `NUGET_PACKAGES` is preserved (its value,
else `<real home>/.nuget/packages`) so builds inside the scenario reuse the package cache. `CLAUDE_PROJECT_DIR`,
`CODENINJA_PROJECT_ROOT` and the git repository overrides (`GIT_DIR`, `GIT_WORK_TREE`, `GIT_INDEX_FILE`,
`GIT_OBJECT_DIRECTORY`, `GIT_COMMON_DIR`) are removed so nothing can target the host project. `CODEX_HOME` is removed
too: CodeNinja prefers it over `~/.codex`, so a host value would let a scenario reuse the host's Codex CLI sign-in.
Other variables, including API keys and `ANTHROPIC_BASE_URL` (which redirects the shipped Claude profiles), are
passed through.

`--state-home DIR` is the one exception to the isolation: `XDG_STATE_HOME` is then `DIR`, an existing folder, while
`HOME` and `XDG_CONFIG_HOME` stay under `<out>/home`. The run's sessions are written under
`DIR/codeninja/sessions`. Session folders that were already there before the run are ignored: they are neither
searched for the session id nor copied. So `<out>/sessions` holds only this run's sessions, and `DIR`'s `auth.json`
is never copied into `<out>`. CodeNinja names a session folder after the project path (`<out>/repo`), so two runs on
the same `DIR` need different `--out` paths; otherwise the second run's sessions land in a folder that counts as
older, and its `session-file` step fails saying so. `result.json` records the folder as `state_home` (`null` without
the option).

### A run with a ChatGPT sign-in

The shipped `chatgpt/gpt-6.1-sol` profile has no API key: it needs a ChatGPT sign-in, which lives in the state
folder (`$XDG_STATE_HOME/codeninja/auth.json`). An isolated scenario has an empty state folder, so CodeNinja would
exit with code 2 (`Cannot use profile 'chatgpt/gpt-6.1-sol': not signed in to ChatGPT; run codeninja login chatgpt`).
Sign in first, into a folder that outlives the container, with `XDG_STATE_HOME` set to it
(`codeninja login chatgpt --device`), and hand that folder to the scenario with `--state-home`. In the container the
folder is a mounted volume, and the output folder is mounted at a path that differs between invocations, for the
reason given under [Isolation](#isolation). Outside the container the same works with
`XDG_STATE_HOME=DIR codeninja login chatgpt --device` and `--state-home DIR`.

The exact commands (sign-in, scenario, verifier, sign-out) are in
[docs/model-profiles.md](../../docs/model-profiles.md#the-live-run-prepared), and only there. This run has not been
made yet: the profile is unverified against the live service, and the run is owed by the operator. The same section
has the profile's sources, what is unverified and what to read when the run fails.

### Artifacts

```
<out>/
  result.json            ok, exit_code, steps [{name, ok, seconds, detail}], exit codes, session id, paths,
                         first_session_lines (lines of the root session file written by session 1; null when
                         unknown) so the resumed session's lines can be told apart
  session-1.pty.log      raw pty output (with ANSI sequences)
  session-1.stdout.txt   ANSI-stripped pty output
  session-1.stderr.txt   stderr (stdout/stdin are the pty; the REPL requires an unredirected stdout)
  session-2.*            the resumed session (run only)
  sessions/              copied evidence: <id>.jsonl (root session), <id>.<n>.jsonl (sub-agent transcripts),
                         root and child *.log.jsonl (diagnostics), <id>.usage (usage ledger)
  repo/                  the fixture copy the scenario ran in (inspect the agent's changes here)
  home/                  the isolated HOME / XDG folders (with --state-home, the state folder is elsewhere)
```

The harness copies only the evidence files listed above into `sessions/`. It skips links, project locks,
rollback journals and [private checkpoints](../../docs/undo.md#storage-recovery-and-cleanup). Those stay in
`XDG_STATE_HOME`, under `<out>/home` by default. Keep that folder private when sharing artifacts.

Steps of `run`: `startup`, `plan-offer`, `edit-turn`, `exit`, `session-file`, `resume`, `resume-turn` (with
`--resume-prompt`), `resume-exit`. A failed step has `failure`: `failed`, `timeout` (the child is killed), `exited`
(pty EOF before the expected marker; the detail carries the exit code) or `exit-code`.

### Prompt detection

The REPL prints `<mode>> ` (`ask> `, `plan> ` or `edit> `) without a sentinel, so detection is heuristic: a turn is
finished when the ANSI-stripped output since the last input ends with `\n<mode>> ` (or is exactly `<mode>> `), or with
the plan offer, and then no output arrives for
`--settle` seconds. A streamed line ending in `ask> ` or similar followed by a network pause longer than
`--settle` could be mistaken for the prompt; raise `--settle` if a model's output makes that likely. Input is sent as
text followed by `\r`.

## The fixture repository

`fixture/` is a small, buildable .NET 11 library with tests:

- `TextStats.slnx`, `src/TextStats` (`TextStatistics.WordCount`, `CharacterCount`), `tests/TextStats.Tests` (xunit);
  `dotnet test TextStats.slnx` passes.
- `CHANGELOG.md` with an `## Unreleased` section, `.gitignore` (`bin/`, `obj/`) and a short `AGENTS.md` (build and
  test command, the changelog rule, the issue tracker). It deliberately says nothing about committing: the hook alone
  enforces that policy and its stderr tells the model (in the profile-tuning runs,
  [story 8.2](../../docs/model-profiles.md#runs), an `AGENTS.md` "do not commit" line made three of four models skip
  the commit, so the hook never fired).
- Project skill `.agents/skills/changelog/SKILL.md` (`name: changelog`): add a `CHANGELOG.md` entry under
  `## Unreleased`.
- Stdio MCP server `fixture` in `.mcp.json` → `python3 tools/mcp/fixture_server.py` (stdlib, newline-delimited
  JSON-RPC). Tools: `get_issue {id}` (`readOnlyHint: true`, usable in every mode; reads `tools/mcp/issues.json`,
  issues `TS-1` and `TS-2`) and `log_work {issue, summary}` (not read-only, edit mode only; kept in memory). An
  unknown issue id returns a tool result with `isError: true`. CodeNinja exposes them as `mcp__fixture__get_issue`
  and `mcp__fixture__log_work`.
- Claude Code PreToolUse hook, unmodified Claude Code format: `.claude/settings.json` registers
  `.claude/hooks/block-git-commit.sh` for the `Bash` matcher.

### The hook's defined action

The hook reads the PreToolUse JSON payload on stdin with `jq`. When the `Bash` command runs `git commit` or
`git push` it writes

```
Blocked by project policy: commits and pushes are made by the maintainer. Leave your changes uncommitted.
```

to stderr and exits 2, which denies the call and hands the reason to the model. Every other command and every other
tool is allowed (exit 0), so it never interferes with editing, building or testing. To trigger it deterministically,
ask the agent to commit its changes.

## Success signal

`harness/success_signal.py [--json] OUT_DIR...` reads `run` folders and checks, from the session files, the diagnostics
logs and `result.json`: (1) a plan file written in plan mode, (2) the plan offer accepted, (3) a `Skill` and an
`mcp__*` call in edit mode, (4) a `git commit`/`push` blocked by the hook with the hook's stderr in the tool result,
(5) a fresh-context review sub-agent with findings, each after the previous one; then zero protocol errors, at least
one provider request and no unparseable diagnostics line, and a clean resume. It prints one table row per run (with
requests, repairs, retry rate and cache-hit rate) and the failure reasons, and exits 0 only when every run passes.
The checks and the latest four-model report are in [docs/success-signal.md](../../docs/success-signal.md).

The four Fireworks runs plus the verifier, in the container (no settings file is needed: the `fireworks/*` profiles are
shipped, and the first run seeds them into the isolated user settings file; `TYPESAFE_API_KEY` is not passed, so Jev
cannot route the review child to another model):

```sh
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

## Offline self-test

Without a model or container: from the repository root, pack and install the tool from the local package only, then
run the harness tests. [`tests/run-all.sh`](../run-all.sh) does the same (after the build and the xunit tests), and
with `--aot` runs them once more against the Native AOT binary ([docs/native-aot.md](../../docs/native-aot.md)).

```sh
T="$PWD/e2e-out/tools"; rm -rf "$T"   # gitignored; not /tmp: /tmp can be a small tmpfs and the install is ~700 MB
dotnet pack src/CodeNinja -c Release -o "$T/nupkg"
cat > "$T/nuget.config" <<EOF
<configuration><packageSources><clear /><add key="local" value="$T/nupkg" /></packageSources></configuration>
EOF
dotnet tool install codeninja --tool-path "$T/bin" --configfile "$T/nuget.config"
CODENINJA_CMD="'$T/bin/codeninja'" python3 -m unittest discover -s tests/e2e/harness -v   # quoted: split with shlex
```

Inside the image: `docker run --rm codeninja-e2e python3 -m unittest discover -s harness -v`.

The tests remove `TYPESAFE_API_KEY` and run against `fake_provider.py`, which serves the Nth scripted response to the
Nth `POST …/chat/completions`, records every request body to a JSONL file, supports a per-response `delay` and
answers HTTP 500 once the script is exhausted. They cover the MCP server, the hook, `smoke`, a full `run` (plan
`Write`, `Skill changelog`, both MCP tools, a blocked `git commit`, a review sub-agent, resume; `success_signal.py`
must pass on it), the verifier's matrix on synthetic run folders (`test_success_signal.py`) and the failure rows
(no plan offer, a hanging turn, a process that exits immediately), and `--state-home`: a full `run` on a state
folder that already holds a dummy `auth.json` and an older session folder, neither of which may reach `--out`.
`test_cli.py` runs `codeninja` directly in isolated folders: `--version`, `--help`, `prompt list`, `profiles` (the
shipped profiles seeded into the isolated user settings file) and `profiles defaults`, a
one-shot `Write` of broken `.py` and `.cs` files whose next request must carry the syntax-check report, with the repo
map in the first request's system prompt, and the operator log (`OperatorLogTests`,
[README.md, Logging](../../README.md#logging)): a one-shot `Read` with the isolated user settings naming a
`logging.file` in a folder that does not exist yet, at `logLevel.default` `Debug`, must create the folder `0700` and
the file `0600`, write one JSON object per line with the nine documented fields, hold a `provider` and a
`tool-call-finished` entry carrying the session id of the run's `<sessionId>.log.jsonl`, and print the same stdout and
exit code as the same run without the setting, which writes no file. With `E2E_REFERENCE_CMD` set to a second command
(split with shlex, like `CODENINJA_CMD`), each of the five CLI basics also runs it, in fresh isolated folders of its
own, and requires the same exit code, stdout and stderr and the same files, by relative path and contents, written
under `HOME` and the XDG folders (each run's folder path is masked first), and the operator log test requires the same
exit code and stdout and the same logged entries (level, category and event, in order); unset, nothing is compared.
`tests/run-all.sh --aot` sets it to the installed tool while it checks the Native AOT binary. Set
`E2E_KEEP_OUT=1` to keep their output folders. The tests that need the tool fail (they are not skipped) when
`codeninja` is not on `PATH` and `CODENINJA_CMD` is unset. Setting `E2E_SKIP_CODENINJA` to any nonblank value (even
`0`) skips them whether or not the tool is available; the others still run (`tests/run-all.sh --no-tool` sets it).

The hook tests here need `bash` and `jq` on `PATH`.

### Real-console paste test

The unit tests build `ConsoleTerminal` with the `readKey`/`keyAvailable` seams or a `StringReader`, so its
real-console wiring never runs there. `harness/test_console_paste.py` starts a real REPL (`--mode ask`) in a pty
against `fake_provider.py`, with the same isolation as `scenario.py` and without `TYPESAFE_API_KEY`, and pins it:

- a paste sent between bracketed-paste markers (`ESC[200~line one\rline two ESC[201~`, then Enter) reaches the model
  as one prompt ending in `line one\nline two`, and after `/exit` bracketed paste is switched off (`ESC[?2004l` follows
  the last `ESC[?2004h`) before the exit session id line. Without the
  `Console.KeyAvailable` fallback (`ConsoleTerminal.cs`, `_keyAvailable`) this test fails;
- Ctrl+C typed on a line (`abc` then byte `0x03`) clears it and the REPL goes on (no request is sent); Ctrl+C typed
  at the empty prompt then exits with code 1 and the raw output ends with `ESC[?2004l`;
- SIGINT sent to the REPL's process group while it waits for a key exits with code 1 and the raw output ends with
  `ESC[?2004l`. Only the `AppDomain.ProcessExit` handler writes it on this path, so without its registration this
  test fails;
- SIGTERM or SIGHUP sent to the process group while the REPL waits for a key ends it by the signal (return code
  `-15` or `-1`) and the raw output ends with `ESC[?2004l`. .NET runs no ProcessExit handler on these signals, so only
  the `PosixSignalRegistration` handlers (`ConsoleTerminal.cs`, `RegisterSignal`) write it; they leave the signal's
  default action in place. Without the SIGTERM registration the SIGTERM test fails, and likewise for SIGHUP;
- SIGTERM during a turn (the scripted answer is delayed) ends the process by the signal and writes no `ESC[?2004l`
  after it, and closing the pty master at the prompt (a hang-up) still ends the process (its exit status is not
  pinned: SIGHUP races the read's EIO).

```sh
CODENINJA_CMD="'$T/bin/codeninja'" python3 -m unittest discover -s tests/e2e/harness -p test_console_paste.py -v
```

`CODENINJA_CMD` follows the rules above (the command runs in the fixture copy, so give an absolute path, e.g.
`"dotnet $PWD/src/CodeNinja/bin/Debug/net11.0/CodeNinja.dll"` for a plain build), and so do `E2E_KEEP_OUT` and
`E2E_SKIP_CODENINJA`. `tests/run-all.sh` and the image's `unittest discover -s harness` include the module.
