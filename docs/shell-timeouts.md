# Bash, Zsh and PowerShell timeouts

The [shell tool](../README.md#shell-tool) takes an optional `timeout` **in milliseconds**, defaulting to 120,000 ms. Pass a positive JSON number. Fractions round up to a whole millisecond: `0.25` gives a 1 ms timer and `1000.5` gives 1,001 ms. Values that parse as zero, negative numbers, `null`, and non-numeric values like quoted strings fail validation before the command starts. There is no unlimited value.

With default settings (all shells):

| Purpose | Tool arguments | Effective limit |
| --- | --- | ---: |
| Short probe | `{"command":"git status","timeout":2000}` | 2 s |
| No override | `{"command":"git status"}` | 120 s |
| Longer build | `{"command":"dotnet build","timeout":300000}` | 300 s |
| Above the cap | `{"command":"dotnet test","timeout":900000}` | 600 s |

## Settings and precedence

Set each shell's cap **in whole seconds** in [settings](../README.md#settings). All default to `600`; restart after changing them.

```json
{
  "tools": {
    "shell": "bash",
    "bash": { "timeout": 30 },
    "zsh": { "timeout": 90 },
    "powershell": { "timeout": 600 },
    "timeoutSeconds": 120
  }
}
```

A command gets the smaller of its `timeout` (or the 120,000 ms default) and the active shell's cap, up to a hard ceiling of 4,294,967,294 ms. Raising a cap does not increase the default. In this example Bash is active and capped at 30 s even without an override. Switching to Zsh gives a 90 s cap and PowerShell keeps its 600 s cap.

`tools.timeoutSeconds` (default `120`) applies to other tool calls, including [MCP](mcp.md) requests. In layered settings, `0` inherits the lower layer and a negative value resets the timeout to 120 seconds. It does **not** shorten a running shell command. It normally caps the wait behind earlier writes or commands in the same batch. Hook, MCP connection, and [LSP](lsp.md) timeouts are separate.

[Verify](verification.md) runs commands directly in both live and snapshot mode. Its limits are 120 s in the queue, 600 s per process and 1,800 s total including the queue. Neither shell caps nor `tools.timeoutSeconds` set these deadlines. A call queued behind Verify in the same batch can wait within Verify's remaining budget and cleanup allowance.

## Zsh command behavior

`Zsh` uses `zsh -f -o PIPE_FAIL -c`. It inherits CodeNinja's `PATH` and exported environment variables. It skips user startup files (including `.zshenv`), not the system `zshenv`. Aliases and unexported variables from your terminal don't carry over.

A pipeline such as `false | true` exits with status 1 instead of hiding the first command's failure. A later successful command can still change the final status.

Unmatched globs are errors. Quote patterns meant for the program, as in `git diff -- '*.cs'`, and quote paths containing spaces or brackets. In ask and plan mode, Zsh rejects unquoted parentheses and braces and unescaped `$` outside single quotes, in addition to the Bash checks. This avoids evaluating glob qualifiers, process substitutions and parameter expansions. Prefix checks help prevent mistakes; they are not a sandbox.

## Command display

Tool activity shows the full shell command in the interactive terminal, on stderr in one-shot runs, and in CodeNinja sub-agent panes. Long lines wrap in the terminal. Additional command lines are indented, and terminal controls such as escape characters appear as `_`. Avoid putting secrets in commands: they can appear in scrollback or captured stderr.

This formatting does not change the command sent to the shell, the [JSONL](jsonl-output.md) `toolCall.input`, or the limits on command output.

## How a command ends

- A completed command returns combined stdout and stderr, followed by `exit code: <n>`.
- A timed-out command returns `error: timed out after <seconds>s` (the effective limit) followed by any captured output, with no exit-code line. Normal [output limits](../README.md#tool-output-truncation) still apply.
- Ctrl+C cancels the command and returns `error: canceled`, not a timeout. Do not rely on partial output.

On timeout or Ctrl+C, CodeNinja tries to stop the process tree. It waits up to one second for the direct child to exit and for the pipes to drain, even if the child has already closed its output streams. This does not undo changes or guarantee cleanup of detached processes. On Windows, even a background command launched by Git Bash can lose its parent process and keep running.
