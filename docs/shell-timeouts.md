# Bash and PowerShell timeouts

The [shell tool](../README.md#shell-tool) takes an optional `timeout` **in milliseconds**, defaulting to 120,000 ms. Pass a positive JSON number. Fractions round up to a whole millisecond: `0.25` gives a 1 ms timer and `1000.5` gives 1,001 ms. Values that parse as zero, negative numbers, `null`, and non-numeric values like quoted strings fail validation before the command starts. There is no unlimited value.

With default settings (Bash or PowerShell):

| Purpose | Tool arguments | Effective limit |
| --- | --- | ---: |
| Short probe | `{"command":"git status","timeout":2000}` | 2 s |
| No override | `{"command":"git status"}` | 120 s |
| Longer build | `{"command":"dotnet build","timeout":300000}` | 300 s |
| Above the cap | `{"command":"dotnet test","timeout":900000}` | 600 s |

## Settings and precedence

Set separate Bash and PowerShell caps **in whole seconds** in [settings](../README.md#settings). Both default to `600`; restart after changing them.

```json
{
  "tools": {
    "shell": "bash",
    "bash": { "timeout": 30 },
    "powershell": { "timeout": 600 },
    "timeoutSeconds": 120
  }
}
```

A command gets the smaller of its `timeout` (or the 120,000 ms default) and the active shell's cap, up to a hard ceiling of 4,294,967,294 ms. Raising a cap does not increase the default. In this example, Bash is capped at 30 s even without an override, while PowerShell keeps its 600 s cap.

`tools.timeoutSeconds` (default `120`) applies to other tool calls, including [MCP](mcp.md) requests. It does **not** shorten a running shell command, though it caps how long a queued command can wait for an earlier write or command in the same batch before starting. Hook, MCP connection, and [LSP](lsp.md) timeouts are separate.

## Command display

Tool activity shows the full Bash or PowerShell command in the interactive terminal, on stderr in one-shot runs, and in CodeNinja sub-agent panes. Long lines wrap in the terminal. Additional command lines are indented, and terminal controls such as escape characters appear as `_`. Avoid putting secrets in commands: they can appear in scrollback or captured stderr.

This formatting does not change the command sent to the shell, the [JSONL](jsonl-output.md) `toolCall.input`, or the limits on command output.

## How a command ends

- A completed command returns combined stdout and stderr, followed by `exit code: <n>`.
- A timed-out command returns `error: timed out after <seconds>s` (the effective limit) followed by any captured output, with no exit-code line. Normal [output limits](../README.md#tool-output-truncation) still apply.
- Ctrl+C cancels the command and returns `error: canceled`, not a timeout. Do not rely on partial output.

On timeout or Ctrl+C, CodeNinja tries to stop the process tree. This does not undo changes or guarantee cleanup of detached processes. On Windows, even a background command launched by Git Bash can lose its parent process and keep running.
