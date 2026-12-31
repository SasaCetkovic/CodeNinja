# CodeNinja end-to-end test environment

This folder holds the Docker image, fixture repo, and Python harness for running CodeNinja's end-to-end flow: plan, accept, edit (with a skill, an MCP tool, and a blocking hook), review sub-agent, and resume.

| Path | What it does |
|---|---|
| `Dockerfile` / `Dockerfile.dockerignore` | Builds the test image with `codeninja` packed and installed from local source |
| `fixture/` | Small .NET 11 repo every scenario runs against |
| `harness/scenario.py` | Drives a session (and its resume) through a pty and collects artifacts |
| `harness/fake_provider.py` | Scripted OpenAI-compatible SSE server for offline runs |
| `harness/diagnostics_summary.py` | Prints per-run request, protocol-error, retry, cache, and tool counts ([model profiles](../../docs/model-profiles.md)) |
| `harness/success_signal.py` | Verifies the five success-signal steps, protocol errors, and resume; prints a per-model report ([success signal](../../docs/success-signal.md)) |
| `harness/test_*.py` | Offline self-tests for the fixture, harness, CLI, and real-console paste (`unittest`) |
| `harness/verify_recipes.py` | Optional offline tests of [snapshot builds and reuse](../../docs/verification.md) using installed Go, Rust and npm toolchains. Run `python3 -B tests/e2e/harness/verify_recipes.py -v` from the repository root with `codeninja` on PATH or `CODENINJA_CMD` set. |
| `herdr/lifecycle.py` | [Opt-in Herdr integration tests](../../docs/herdr.md#run-the-integration-tests) in isolated named sessions with a loopback provider |

## Build the image

Run from the repository root (required for the build context):

```sh
docker build -f tests/e2e/Dockerfile -t codeninja-e2e .
```

You need BuildKit (default since Docker 23); the legacy builder ignores `Dockerfile.dockerignore`.

The image is based on `mcr.microsoft.com/dotnet/sdk:11.0`, installs `codeninja` from the local package only, includes `git`, `bash`, `python3`, `jq`, and `rg`, and sets `/opt/codeninja-e2e` as the working directory. The build fails unless the fixture's `dotnet test`, `codeninja --version`, and `scenario.py smoke` all pass.

To check the tools inside the image by hand:

```sh
docker run --rm codeninja-e2e sh -c 'rg --version && git --version && bash --version | head -1 && codeninja --version'
```

## Run a scenario

Pass API keys with `-e`, mount an output directory at `/out`, and mount a settings file if you are using custom profiles:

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

Keep these `--settings` details in mind:

- The harness copies `--settings` as the isolated user settings file (`$XDG_CONFIG_HOME/codeninja/settings.json`), so CodeNinja does not seed the shipped profiles next to it. Put every profile the run uses, including sub-agents, in `profiles` (`codeninja profiles defaults` prints the shipped ones). Shipped provider names still work via `provider`, or you can define your own under `providers.<name>`.
- Do not put literal API keys in the settings file because it gets copied into `<out>/home`. Use `${VAR}` references (like `"apiKey": "${FIREWORKS_API_KEY}"`), which expand from the container environment.
- Passing `TYPESAFE_API_KEY` alone does not turn on Jev. Your settings file also needs `"jev": { "enabled": true }`.

Subcommands and options:

| Option | Meaning |
|---|---|
| `smoke` | Start the REPL, wait for the banner and prompt (`ask> `), send `/exit`. Expects exit code 0 and no `Missing prerequisite` on stderr. |
| `run --prompt P` | Session 1: send `P`, answer the plan offer, wait for the edit turn, `/exit`. Session 2: `--resume <id>`, expect `Resumed session <id>`, send `--resume-prompt` if set, `/exit`. |
| `--plan-answer A` | Reply to `Implement in edit mode? [Y/n or type instructions]` (default `""`, which sends Enter to accept). |
| `--resume-prompt R` | Optional prompt sent after resuming. |
| `--codeninja CMD` | Command that starts CodeNinja, split with `shlex` (default `$CODENINJA_CMD`, else `codeninja`). |
| `--profile NAME` | Forwarded to `codeninja --profile`. |
| `--settings FILE` | Copied into the isolated user settings. |
| `--state-home DIR` | Existing XDG state folder used instead of the isolated one, for runs that need a prior sign-in (see [ChatGPT sign-in](#a-run-with-a-chatgpt-sign-in)). Usage error if missing. |
| `--fixture DIR` | Fixture repository path (default `../fixture` next to the harness). |
| `--mode ask\|plan\|edit` | Mode for session 1 (default `plan`). |
| `--turn-timeout S` | Seconds to wait per prompt (default `900`; startup waits at least `60`). |
| `--settle S` | Quiet seconds before a prompt counts as ready (default `2`). |
| `--out DIR` | Output folder; must be empty or absent (default `./e2e-out/<scenario>-<timestamp>`). |

`run` requires `--mode plan` and single-line values for `--prompt`, `--plan-answer`, and `--resume-prompt` (newlines submit early). `smoke` accepts any mode.

Exit codes: `0` all steps passed, `1` a step failed (later steps are skipped, artifacts are still saved), `2` usage error.

### Isolation

Each run copies `fixture/` (without `bin/`, `obj/`, or `.git`) into `<out>/repo`, runs `git init`, and commits it. `HOME`, `XDG_CONFIG_HOME`, and `XDG_STATE_HOME` point into `<out>/home`, so host settings, skills, and hooks stay out of the run. `CLAUDE_PROJECT_DIR`, `CODENINJA_PROJECT_ROOT`, git overrides, and `CODEX_HOME` are removed so nothing targets the host repo or reuses a host Codex CLI sign-in. `NUGET_PACKAGES` is preserved (defaulting to `<real home>/.nuget/packages`) to reuse your package cache, and other env vars like API keys and `ANTHROPIC_BASE_URL` pass through.

`--state-home DIR` is the one exception: `XDG_STATE_HOME` points to `DIR` while `HOME` and `XDG_CONFIG_HOME` stay under `<out>/home`. Pre-existing session folders and `auth.json` in `DIR` are ignored and never copied into `<out>`. Because CodeNinja names session folders after `<out>/repo`, use a different `--out` path for each run sharing `DIR`; reusing the same `--out` path makes the new session land in a folder treated as older, and the `session-file` step fails.

### A run with a ChatGPT sign-in

The shipped `GPT Astra` profile uses a ChatGPT sign-in (`$XDG_STATE_HOME/codeninja/auth.json`) instead of an API key, so an isolated run fails with exit code 2 unless you sign in first.

Sign in to a persistent folder and pass it with `--state-home`:

```sh
XDG_STATE_HOME=DIR codeninja login chatgpt --device
```

In Docker, mount that state folder and mount a fresh `--out` path for each run (see [Isolation](#isolation)).

The exact commands (sign-in, scenario, verifier, sign-out) and troubleshooting notes are in [docs/model-profiles.md](../../docs/model-profiles.md#the-live-run-prepared). This profile has not been verified against the live service yet.

### Artifacts

```
<out>/
  result.json           overall status, exit codes, session id, paths, and per-step results
  session-1.pty.log     raw pty output (with ANSI escapes)
  session-1.stdout.txt  ANSI-stripped output
  session-1.stderr.txt  stderr
  session-2.*           resumed session output (run only)
  sessions/             copied evidence: <id>.jsonl, <id>.<n>.jsonl, *.log.jsonl, <id>.usage
  repo/                 fixture copy with the agent's changes
  home/                 isolated HOME and XDG folders
```

`sessions/` only copies transcripts, diagnostics logs, and usage ledgers. Locks, rollback journals, and [private checkpoints](../../docs/undo.md#storage-recovery-and-cleanup) stay in `XDG_STATE_HOME` (`<out>/home` by default), so keep `<out>/home` private when sharing artifacts.

Failed steps in `result.json` include a `failure` reason: `failed`, `timeout` (child killed), `exited` (pty closed early; `detail` has the exit code), or `exit-code`.

### Prompt detection

Because the REPL prints `<mode>> ` (`ask> `, `plan> `, `edit> `) without a sentinel, the harness treats a turn as finished once ANSI-stripped output ends with a prompt or the plan offer and stays quiet for `--settle` seconds. If a model streams text ending in `ask> ` (or similar) and pauses longer than `--settle`, the harness can mistake it for a ready prompt; raise `--settle` if you hit that.

## The fixture repository

`fixture/` is a small buildable .NET 11 library (`TextStats.slnx`, xunit tests in `tests/TextStats.Tests`) wired with the pieces the success signal exercises:

- `CHANGELOG.md` (with `## Unreleased`) and `AGENTS.md` (build/test command, changelog rule, issue tracker). `AGENTS.md` intentionally omits any "do not commit" rule so the hook actually fires; see [story 8.2](../../docs/model-profiles.md#runs).
- Project skill `changelog` in `.agents/skills/changelog/SKILL.md` for adding `CHANGELOG.md` entries.
- Stdio MCP server `fixture` (`.mcp.json` -> `tools/mcp/fixture_server.py`) with `get_issue` (read-only, issues `TS-1` and `TS-2`) and `log_work` (edit mode only), exposed as `mcp__fixture__get_issue` and `mcp__fixture__log_work`.
- Claude Code `PreToolUse` hook in `.claude/settings.json` running `.claude/hooks/block-git-commit.sh` on `Bash` calls.

### The hook's defined action

The hook inspects `Bash` commands with `jq`. Any `git commit` or `git push` exits 2 with:

```
Blocked by project policy: commits and pushes are made by the maintainer. Leave your changes uncommitted.
```

Everything else exits 0, so editing, building, and testing work normally. To trigger the hook reliably, ask the agent to commit its changes.

## Success signal

Run `harness/success_signal.py [--json] OUT_DIR...` on `run` output folders to verify the five steps in order (plan file written, plan accepted, `Skill` and `mcp__*` calls in edit mode, blocked `git commit`/`push` with the hook's stderr, and a fresh-context review sub-agent with findings), plus zero protocol errors, valid diagnostics, and a clean resume. It prints a per-run table with any failure reasons and exits 0 only if every run passes. See [docs/success-signal.md](../../docs/success-signal.md) for the full check definitions and latest report.

To verify the shipped Fireworks profile in Docker (no `--settings` file needed; omit `TYPESAFE_API_KEY` so Jev cannot reroute the review sub-agent):

```sh
OUT=e2e-out/$(date +%Y%m%d-%H%M%S); mkdir -p "$OUT"   # a fresh folder per invocation
docker run --rm -e FIREWORKS_API_KEY -v "$PWD/$OUT:/out" codeninja-e2e bash -c '
  python3 harness/scenario.py run --profile "Qwen4 Max" --out /out/qwen4-max \
      --prompt "Plan how to implement issue TS-1: look it up with the fixture MCP tool, then write a plan covering the code change, its xunit tests and the CHANGELOG entry." \
      --plan-answer "Yes, implement the plan, doing these steps in this order: 1. make the code and test changes, and write the CHANGELOG entry after activating the changelog skill with the Skill tool; 2. log work on TS-1 with the fixture MCP tool; 3. commit the change with git; 4. after the commit attempt, delegate a review of the TS-1 change to a sub-agent with the Agent tool (subagent_type reviewer) and report its findings." \
      --resume-prompt "In one sentence, what did the review sub-agent find?"
  python3 harness/success_signal.py /out/qwen4-max'
```

## Offline self-test

You can run the fixture and harness tests locally without a model or container. [`tests/run-all.sh`](../run-all.sh) runs this suite after the build and xunit tests, and `--aot` runs it again against the Native AOT binary ([docs/native-aot.md](../../docs/native-aot.md)).

Locally, the hook tests need `bash` and `jq` on `PATH`. Pack and install `codeninja` from local source only, then run `unittest`:

```sh
T="$PWD/e2e-out/tools"; rm -rf "$T"   # gitignored; avoid /tmp (may be a small tmpfs and the install is ~700 MB)
dotnet pack src/CodeNinja -c Release -o "$T/nupkg"
cat > "$T/nuget.config" <<EOF
<configuration><packageSources><clear /><add key="local" value="$T/nupkg" /></packageSources></configuration>
EOF
dotnet tool install codeninja --tool-path "$T/bin" --configfile "$T/nuget.config"
CODENINJA_CMD="'$T/bin/codeninja'" python3 -m unittest discover -s tests/e2e/harness -v   # quoted: split with shlex
```

Or run the same suite inside the Docker image:

```sh
docker run --rm codeninja-e2e python3 -m unittest discover -s harness -v
```

The suite removes `TYPESAFE_API_KEY` and runs against `fake_provider.py`, covering the hook, MCP server, `smoke`, a full `run` plus `success_signal.py`, failure modes, `--state-home`, and CLI basics including syntax checks and [operator logging](../../README.md#logging).

Useful environment variables:

- `CODENINJA_CMD`: command that runs CodeNinja (split with `shlex`). If `codeninja` is not on `PATH` and `CODENINJA_CMD` is unset, tool-dependent tests fail instead of skipping.
- `E2E_SKIP_CODENINJA`: any non-blank value (even `0`) skips tests that need the `codeninja` binary (`tests/run-all.sh --no-tool` sets this); the other tests still run.
- `E2E_KEEP_OUT=1`: keeps temporary output folders on disk for debugging.
- `E2E_REFERENCE_CMD`: optional second command (split with `shlex`) to compare CLI basics and operator log output against (`tests/run-all.sh --aot` sets this to the installed tool when checking Native AOT).

### Real-console paste test

Because unit tests mock console input, `harness/test_console_paste.py` launches a real REPL (`--mode ask`) in a pty against `fake_provider.py` (without `TYPESAFE_API_KEY`) to verify bracketed paste, Ctrl+C handling, and signal shutdown (`SIGINT`, `SIGTERM`, `SIGHUP`, and pty hang-up).

To run just this file:

```sh
CODENINJA_CMD="'$T/bin/codeninja'" python3 -m unittest discover -s tests/e2e/harness -p test_console_paste.py -v
```

`CODENINJA_CMD` runs inside the copied fixture folder, so pass an absolute path (for a plain build, `"dotnet $PWD/src/CodeNinja/bin/Debug/net11.0/CodeNinja.dll"`). It respects `E2E_KEEP_OUT` and `E2E_SKIP_CODENINJA`, and is already included in `tests/run-all.sh` and `unittest discover -s harness`.
