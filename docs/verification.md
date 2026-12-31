# Coordinated .NET verification

`Verify` builds and tests one configured solution in the **live checkout**. It is off by default. To opt in for a trusted project, add this to its settings and restart CodeNinja:

```json
{
  "tools": {
    "verify": { "mode": "live", "solution": "CodeNinja.slnx" }
  }
}
```

Use a regular `.sln` or `.slnx` inside the checkout, without links; use forward slashes for nested paths. The selected .NET SDK must be available through `dotnet` on `PATH`. Verify supports SDK-style C# projects with a single modern .NET target per project and standard Debug outputs. Tests require one single-target xUnit project using VSTest (`Microsoft.NET.Test.Sdk` and `xunit.runner.visualstudio`). Unsupported layouts, including redirected build outputs, may be refused.

## Permissions

Use trusted **edit** mode with the `standard` harness, or a `custom` harness listing both `Verify` and the selected shell (`Bash`, `Zsh` or `PowerShell`). Child tool grants and the current mode still apply, including on wakes. `Verify` requires effective access to the selected shell even though it runs `dotnet` directly. It isn't available under restricted startup or in the `lean` or `minimal` harness. MSBuild and tests execute project code; `writeScope` does not sandbox them. No call can override the solution, command, flags, working directory or environment.

Normal pre- and post-tool hooks apply. A hook matching only the shell name won't match `Verify`: add a `PreToolUse` rule with `"matcher": "^Verify$"` and a policy script that checks `tool_input.action`, `filters` and `follow_edits` as needed. [Hook rewrites](../README.md#hook-input-and-output) are revalidated. A post-hook denial can't undo execution.

## Requests and results

These are tool calls, not terminal commands:

```text
Verify {"action":"build"}
Verify {"action":"test","filters":["FullyQualifiedName~CodeNinja.Tests.Cli.ChatSchedulerTests","FullyQualifiedName~CodeNinja.Tests.Cli.VerifyLaneTests"]}
Verify {"action":"test","follow_edits":true}
```

- Only `test` accepts `filters`. Omit them to run the solution tests. Otherwise supply 1–8 distinct simple fully qualified name filters like `FullyQualifiedName~Dotted.Name`. Each filter gets a separate test run. Combine them in one call rather than submitting them one at a time.
- Nearby requests from different agents in one session can share a Debug build with warnings treated as errors. Tests use that group's outputs with `--no-build --no-restore` and run serially before the next group. A failed build blocks its dependent tests without starting them. Test success requires fresh, matching TRX evidence with at least one test executed and no failures; no match or an all-skipped run is not a pass.
- Build and test results identify the build and its live observation. A test ID on a blocked result doesn't mean tests ran. Limits are 120 seconds in the verification queue, 600 seconds per command, and 1,800 seconds total including the queue. Canceling a caller doesn't cancel a build another caller still needs. Progress or command output doesn't reset the deadline.
- Source and output checks can detect drift during a build or test. If sources change during compilation, `follow_edits: true` allows one fresh build within the original time limit; otherwise resubmit after edits settle. It does not retry a stable compilation failure or rerun a completed test. Treat changed or inconclusive results as evidence only for what the result describes, not a pass for the latest files.

For a compiler error with a matching source location, the `verify` chat sender can notify a native file claimant or the agent whose last write still matches the file. It groups locations by owner and leaves out compiler prose. If any caller's output policy blocks the notice, the inputs change, or ownership transfers, the coordinator withholds it. A later successful build can announce recovery without waking anyone. These notices do not automatically retry tests.

## Live checkout limits and recovery

Each group requests a non-incremental build with build servers disabled. This avoids trusting old binaries after an edit that preserved a timestamp. On cancellation CodeNinja attempts to kill the process tree and checks the direct process exit and output pipes. It cannot confirm termination of detached descendants that closed those pipes. Do not opt in for recipes that leave background output writers running.

Verify makes bounded observations of the checkout, including dirty and untracked inputs it scans and expected Debug artifacts. It excludes state, logs, sensitive paths and ordinary output directories from source checks. It does not freeze files, cover every possible external input, or detect all intervening changes that are subsequently reverted. It never uses a previous group's success as a cached result.

The output lane coordinates participating Verify calls in the same checkout and across processes sharing the project state directory. Raw shell commands, other CLIs, editors and processes with a separate state directory bypass it. Avoid running competing builds manually. Smoke tests, benchmarks, `tests/run-all.sh --no-tool` and `tests/run-all.sh` are separate checks; schedule any that share outputs after the Verify queue drains. Verify doesn't post an integration verdict or close issues.

If Verify reports an unsafe lane after an interruption or incomplete cleanup, **confirm that all build and test processes have stopped and clean their outputs first**. Then remove `verify.dirty` from the project state directory beside the session files (under `$XDG_STATE_HOME/codeninja/sessions/`, default `~/.local/state/codeninja/sessions/`). Do not delete `verify.lock`: its presence alone isn't evidence of an active run.
