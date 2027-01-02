# Coordinated verification

`Verify` is **off by default**. Configure one target in trusted project settings and restart CodeNinja. For example:

```json
{
  "tools": {
    "verify": { "mode": "snapshot", "solution": "CodeNinja.slnx" }
  }
}
```

- `live` requires a .NET `solution` and runs in the checkout.
- `snapshot` requires exactly one of `solution` or [command `recipe`](#command-recipes). It runs in a private copy outside the checkout, never falling back to live execution.

## Permissions

Use trusted **edit** mode with the `standard` harness, or a `custom` harness listing both `Verify` and the selected shell (`Bash`, `Zsh` or `PowerShell`). Child tool grants and the current mode still apply, including on wakes. Restricted startup and the `lean` and `minimal` harnesses don't expose Verify. Calls can't override commands, paths, flags or environment.

**Neither the mirror nor `writeScope` is a sandbox.** Builds and tests execute project code with the runner's permissions. Use only trusted commands that don't leave background writers. Cancellation attempts to kill the process tree but can't confirm termination of detached descendants that closed the output pipes.

Normal hooks apply to every caller, including shared and reused builds. Shell-name matchers don't cover Verify. Add a `PreToolUse` rule with `"matcher": "^Verify$"` and a policy script checking `tool_input.action` and any `filters` or `follow_edits`. [Hook rewrites](../README.md#hook-input-and-output) are revalidated. A post-hook denial can't undo execution.

## Requests and results

These are tool calls, not terminal commands:

```text
Verify {"action":"build"}
Verify {"action":"test"}
```

`test` includes a build when one is configured. Nearby requests from different agents in one room can share a build; tests run serially against its outputs. A failed build blocks dependent tests without starting them, even if the result includes a test ID. Resubmit after repair, not by polling or starting a competing shell build.

Limits: 64 waiters per room, eight callers per group, 120 seconds in the queue, 600 seconds per command and 1,800 seconds total including the queue. Progress doesn't reset deadlines. Canceling a caller doesn't cancel a build another active caller needs.

## .NET solutions

Use a regular checkout-relative `.sln` or `.slnx` without links, with `/` for nested paths and `dotnet` on `PATH`. Verify supports SDK-style C# projects with a single modern .NET target per project and standard Debug outputs. In a `.sln`, enable every project for `Debug|Any CPU`; enabling it only for `Debug|x64` doesn't count. Builds are non-incremental, with warnings treated as errors and build servers disabled.

Tests require one single-target project with direct references to `Microsoft.NET.Test.Sdk`, `xunit` and `xunit.runner.visualstudio`. They run with `--no-build --no-restore` and require fresh TRX results for that project's Debug DLL. The DLL name defaults to the project name; you can override it with one unconditional, literal `AssemblyName` in the `.csproj`.

```text
Verify {"action":"test","filters":["FullyQualifiedName~ChatSchedulerTests","FullyQualifiedName~VerifyLaneTests"]}
```

In either mode, omit `filters` for all solution tests or combine 1–8 distinct `FullyQualifiedName~Dotted.Name` or `FullyQualifiedName=Dotted.Name` filters in one `test` request. Each runs separately. No match or only skips isn't a pass. Smoke tests, benchmarks and this repository's `tests/run-all.sh` checks are separate. Verify doesn't post an integration verdict or close issues.

For `CodeNinja.slnx`, set the `GrammarInputs` environment variable before launching CodeNinja to avoid grammar downloads. Point it at a [preseeded cache of verified, hash-named inputs](tree-sitter-grammars.md) outside the checkout, not at a working tree's `obj` directory. Offline builds also need a populated NuGet cache.

## Command recipes

These examples are alternative **`tools.verify` values**. A recipe replaces the lower layer's entire recipe. Supply `build`, `test`, or both. The tool only exposes the configured actions, plus optional selectors if you define `filterArgs`.

**Build only:** this is enough for a Go project. Verify copies the sources, builds in the copy, and fingerprints the generated artifacts. A later unchanged request reuses the build.

```json
{"mode":"snapshot", "recipe":{"build":["go", "build", "-o", "out/app", "."]}}
```

**Test-only Python:** put `42` in `value.txt` and save the script below as `check.py`. This example needs only Python 3 and works offline. Only `Verify {"action":"test"}` is supported, and each call runs the script afresh.

```json
{
  "mode": "snapshot",
  "recipe": {
    "inputs": ["check.py", "value.txt"],
    "test": ["python3", "-I", "-B", "-S", "check.py", "{report}"]
  }
}
```

```python
import sys
from pathlib import Path

assert int(Path("value.txt").read_text(encoding="utf-8")) == 42
Path(sys.argv[1]).write_text(
    '<testsuite name="values" tests="1" failures="0" errors="0" skipped="0">'
    '<testcase name="answer"/></testsuite>', encoding="utf-8")
```

Verify supplies a private JUnit report path as `sys.argv[1]`. Look for `passed T…` and `snapshot S…` in the result. No report is written to the checkout.

**Filtered pytest:** use an installed project virtual environment, disable pytest's working-directory cache and ask for JUnit XML. The interpreter runs the private copy, not the live tests.

```json
{
  "mode": "snapshot",
  "recipe": {
    "test": [".venv/bin/python", "-m", "pytest", "-p", "no:cacheprovider", "--junitxml", "{report}", "tests"],
    "filterArgs": ["-k", "{filter}"]
  }
}
```

With `filterArgs`, `Verify {"action":"test","filters":["parser and not slow","serializer"]}` runs two separate checks. Each appends the configured arguments, replacing one standalone `{filter}` with a single selector, not shell text. Omit `filters` to run the original command unchanged. Supply 1–8 distinct selectors of up to 256 characters each, not flags, absolute paths or traversal. Without `filterArgs`, selectors aren't offered.

**Node.js with explicit file selection:** `build.mjs` produces `dist/` and `check.mjs` tests those artifacts. Here `check.mjs` prints a final stdout line with actual counts, for example `codeninja-tests: passed=12 failed=0 skipped=1`.

```json
{
  "mode": "snapshot",
  "recipe": {
    "inputs": ["src/**/*.js", "*.mjs", "package.json"],
    "exclude": ["src/**/fixtures/large"],
    "outputs": ["dist"],
    "build": ["node", "build.mjs"],
    "test": ["node", "check.mjs"]
  }
}
```

Use a standalone `"{report}"` argument for a fresh JUnit XML path (4 MiB maximum). Supply `testsuite` or `testsuites` with named `testcase` entries and consistent counts. Otherwise use the exact final stdout format above. A runner such as `go test` that doesn't produce either format needs a reporter or wrapper. Passing requires exit zero, at least one pass and no failures or errors.

### Discovery and overrides

- Omit `inputs` to scan working files, including untracked files, without requiring Git. Discovery skips sensitive paths, repository and agent state, common generated trees such as `target`, `dist`, `out`, `build`, `node_modules`, `.venv` and `__pycache__`, and declared outputs. Use `exclude` to omit additional paths.
- Omit `outputs` to infer artifacts from new files and directories created by the build. A build producing no nonempty artifact can run, but won't be reused. When declaring outputs explicitly, each pattern must select a nonempty file or a directory containing one. Tests must leave the copied inputs and artifact tree unchanged.
- Each optional list accepts 1–64 case-sensitive, checkout-relative paths using `/`. `*` and `?` match within a segment; `**` matches zero or more segments. Matching a directory selects its subtree. Each explicit input pattern must match; exclusions take precedence. Name a generated directory explicitly to include it. Don't select secrets, state, symlinks or overlapping literal input and output roots.

### Tools and environment

Use fixed argument arrays (1–64 entries), not a shell string. Bare executables resolve via `PATH`; `./check` and `tools/build` run inside the copy and must be included. Windows requires executable files rather than `.cmd` or `.bat` shims. There is no shell expansion.

`environment` defaults to `development`. Commands get the user's home, selected language-tool and cache settings, filtered `PATH` and private temporary storage, not the whole process environment. The runner can use installed `.venv/bin` or `venv/bin` tools (`Scripts` on Windows) and `node_modules/.bin` from the checkout. Node gets `NODE_PATH`; loaders that ignore it, including native ESM resolution, may need a project wrapper. The installed dependencies are not copied. Set `"environment":"isolated"` for a temporary home, minimal environment and no checkout-installed tool lookup. Neither setting sandboxes a command.

## Snapshot freshness and reuse

A snapshot ID (`S…`) fingerprints the copied paths, modes and file bytes, including dirty, untracked and ignored inputs. It doesn't represent an atomic checkout read or a Git commit. .NET scans the checkout except [non-inputs](../src/CodeNinja/Cli/VerifyInputs.cs) such as outputs, logs, state and sensitive paths. Recipes use automatic discovery unless `inputs` narrows the selection. Scans are bounded to 50,000 entries and 48 path components, with input limits of 16 MiB per file and 256 MiB total, and output limits of 128 MiB per file and 512 MiB total. These are inspection limits, not disk quotas.

Each room has one private mirror. Requests arriving during compilation can share it only after the checkout inputs are revalidated. Verify checks private inputs and artifacts and reports checkout freshness separately: `current` means a match at the check, `superseded` means the checkout changed, and `unknown` means a match couldn't be established. A pass in the latter two cases applies only to that snapshot. Resubmit for current files; snapshots don't accept `follow_edits`.

Each room keeps at most one successful build. A cache miss starts from a clean copy. **Test results are never cached.** If the room reports unsafe snapshot outputs, check for stray processes and start a new room.

- Command recipes reuse builds by default. Verify checks the build command, executable bytes, platform, effective environment and available local installation metadata such as Python distribution records and npm's installed package lock. No lock file is required. Test filters aren't build inputs. If a build depends on external state that these checks cannot detect (for example a manually patched package with unchanged installation metadata), set `"reuse": false` or start a fresh room after changing it.
- .NET snapshots automatically reuse the last successful build when the source, toolchain and artifact fingerprints still match. This works for multi-project solutions, including CodeNinja itself, without pinning an SDK or locking NuGet packages. Verify checks the `dotnet` executable, SDK selected in the mirror (`dotnet --version`), build arguments and platform. It checks the built files and NuGet-generated assets in the mirror, not remote feeds. A later test request can use `reused B1` even with different filters; the tests still run. If a fingerprint is missing or changes, Verify builds again.

## Live checkout limits and recovery

Live observations (`L…`) detect some source and output drift, but can't exclude an intervening change and reversal. Live mode never reuses a previous group's build. `Verify {"action":"test","follow_edits":true}` allows one fresh build if sources change during compilation, within the original deadline. This option also works with `build`; it doesn't retry stable failures or completed tests. Resubmit inconclusive results after edits settle.

For matching compiler locations, the `verify` chat sender can mention a native file claimant or matching last writer without including compiler prose. When `chat.maxMessageChars` allows, the notice also names the agent in the text so main knows not to repeat the mention. The mention doesn't guarantee the agent woke up or started a fix. Changed ownership, stale inputs or caller output policy can suppress notices. A later successful build can announce recovery without waking anyone or retrying tests.

The Herdr App’s **Review** tab separates public `verify` build notices from main’s explicit `ChatPost` integration reports (`passed`, `failed`, `partial` or `not_run`). A recovery notice says nothing about tests. Main should include the checks, results and remaining gaps in the report. Both lists show recent excerpts with message IDs; the full posts stay in session chat across resume and handoff. Private Verify output never populates either list automatically.

The live output lock coordinates participating Verify calls across processes sharing the project state directory. Raw commands, other CLIs, editors and separate state directories bypass it. Schedule checks sharing outputs after the queue drains.

If Verify reports an unsafe live lane, **confirm that all build and test processes have stopped and clean their outputs first**. Then remove `verify.dirty` from the project state directory beside the session files (under `$XDG_STATE_HOME/codeninja/sessions/`, default `~/.local/state/codeninja/sessions/`). Don't delete `verify.lock`: its presence alone isn't evidence of an active run.
