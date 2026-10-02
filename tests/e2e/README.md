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
  harness/test_scenario.py offline self-test of fixture + harness (stdlib unittest)
```

## Build the image

From the repository root (the build context must be the repo root):

```sh
docker build -f tests/e2e/Dockerfile -t codeninja-e2e .
```

The build needs BuildKit (the default builder since Docker 23): `Dockerfile.dockerignore` and the `# syntax=`
directive depend on it. With the legacy builder the ignore file is not applied.

The image is based on `mcr.microsoft.com/dotnet/sdk:10.0` and contains `git`, `bash`, `python3`, `jq`, `rg` 15.1.0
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
expanded from the container environment). The settings file is copied into `<out>/home`, so reference keys as
`${VAR}` (e.g. `"apiKey": "${FIREWORKS_API_KEY}"`) rather than writing literal keys into it:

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
| `smoke` | start the REPL, wait for the banner and `> `, send `/exit`; expects exit code 0 and no `Missing prerequisite` on stderr |
| `run --prompt P` | session 1: send `P` in `--mode`, answer the plan offer, wait for the edit turn, `/exit`; session 2: `--resume <id>`, expect `Resumed session <id>`, send `--resume-prompt` (if given), `/exit` |
| `--plan-answer A` | answer to `Implement in edit mode? [Y/n or type instructions]` (default `""` = Enter = accept) |
| `--resume-prompt R` | prompt sent after resuming (optional) |
| `--codeninja CMD` | command that starts CodeNinja, split with shlex (default `$CODENINJA_CMD`, else `codeninja`) |
| `--profile NAME` | passed to codeninja as `--profile` |
| `--settings FILE` | copied to the isolated user settings |
| `--fixture DIR` | fixture repository (default `../fixture` next to the harness) |
| `--mode ask\|plan\|edit` | mode of the first session (default `plan`) |
| `--turn-timeout S` | seconds to wait for each prompt (default 900) |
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
`GIT_OBJECT_DIRECTORY`, `GIT_COMMON_DIR`) are removed so nothing can target the host project. Other variables, including API keys, are passed through.

### Artifacts

```
<out>/
  result.json            ok, exit_code, steps [{name, ok, seconds, detail}], exit codes, session id, paths
  session-1.pty.log      raw pty output (with ANSI sequences)
  session-1.stdout.txt   ANSI-stripped pty output
  session-1.stderr.txt   stderr (stdout/stdin are the pty; the REPL requires an unredirected stdout)
  session-2.*            the resumed session (run only)
  sessions/              copied session folder: <id>.jsonl (root session), <id>.<n>.jsonl (sub-agent
                         transcripts), <id>.log.jsonl (diagnostics log)
  repo/                  the fixture copy the scenario ran in (inspect the agent's changes here)
  home/                  the isolated HOME / XDG folders
```

Steps of `run`: `startup`, `plan-offer`, `edit-turn`, `exit`, `session-file`, `resume`, `resume-turn` (with
`--resume-prompt`), `resume-exit`. A failed step has `failure`: `failed`, `timeout` (the child is killed), `exited`
(pty EOF before the expected marker; the detail carries the exit code) or `exit-code`.

### Prompt detection

The REPL prints `> ` without a sentinel, so detection is heuristic: a turn is finished when the ANSI-stripped output
since the last input ends with `\n> ` (or is exactly `> `), or with the plan offer, and then no output arrives for
`--settle` seconds. A streamed Markdown blockquote line ending in `> ` followed by a network pause longer than
`--settle` could be mistaken for the prompt; raise `--settle` if a model's output makes that likely. Input is sent as
text followed by `\r`.

## The fixture repository

`fixture/` is a small, buildable .NET 10 library with tests:

- `TextStats.slnx`, `src/TextStats` (`TextStatistics.WordCount`, `CharacterCount`), `tests/TextStats.Tests` (xunit);
  `dotnet test TextStats.slnx` passes.
- `CHANGELOG.md` with an `## Unreleased` section, a short `AGENTS.md`, `.gitignore` (`bin/`, `obj/`).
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

## Offline self-test

Without a model or container: pack and install the tool from the local package only, then run the harness tests.

```sh
P=$(mktemp -d); B=$(mktemp -d)
dotnet pack src/CodeNinja -c Release -o "$P"
cat > "$P/nuget.config" <<EOF
<configuration><packageSources><clear /><add key="local" value="$P" /></packageSources></configuration>
EOF
dotnet tool install codeninja --tool-path "$B" --configfile "$P/nuget.config"
CODENINJA_CMD="$B/codeninja" python3 -m unittest discover -s tests/e2e/harness -v
```

Inside the image: `docker run --rm codeninja-e2e python3 -m unittest discover -s harness -v`.

The tests remove `TYPESAFE_API_KEY` and run against `fake_provider.py`, which serves the Nth scripted response to the
Nth `POST …/chat/completions`, records every request body to a JSONL file, supports a per-response `delay` and
answers HTTP 500 once the script is exhausted. They cover the MCP server, the hook, `smoke`, a full `run` (plan
`Write`, `Skill changelog`, both MCP tools, a blocked `git commit`, a review sub-agent, resume) and the failure rows
(no plan offer, a hanging turn, a process that exits immediately, missing `--prompt`). Set `E2E_KEEP_OUT=1` to keep
their output folders. The tests that need the tool fail (they are not skipped) when `codeninja` is not on `PATH` and
`CODENINJA_CMD` is unset.

The hook tests here and `FixtureRepositoryTests` (part of the normal `dotnet test CodeNinja.slnx` run) need `bash`
and `jq` on `PATH`.

`tests/CodeNinja.Tests/E2e/FixtureRepositoryTests.cs` additionally loads the fixture with CodeNinja's own settings,
skill and hook code in the normal `dotnet test CodeNinja.slnx` run.
