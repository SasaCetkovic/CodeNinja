# Bash and PowerShell timeouts

The [shell tool](../README.md#shell-tool) takes an optional `timeout` **in milliseconds** for one command. Use a positive JSON number, not a quoted string. Omit the argument for the default; `null`, `0`, negative numbers and nonnumeric values fail validation before the command starts. There is no unlimited value.

With the default settings, these tool arguments work for either shell, subject to the usual mode and permission checks:

| Purpose | Tool arguments | Effective limit |
| --- | --- | ---: |
| Short probe | `{"command":"git status","timeout":2000}` | 2 s |
| No override | `{"command":"git status"}` | 120 s |
| Longer build | `{"command":"dotnet build","timeout":300000}` | 300 s |
| Above the cap | `{"command":"dotnet test","timeout":900000}` | 600 s |

## Settings and precedence

Set independent caps **in whole seconds** in [settings](../README.md#settings). Both default to `600`. Restart after changing them. For example:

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

The limit is the smaller of the requested duration (120,000 ms if omitted) and the selected shell's cap. Here, Bash gets at most 30,000 ms, even with no override. Switching to PowerShell leaves the table above unchanged. Raising a cap alone does not increase the default. The runtime timer imposes a final ceiling of 4,294,967,294 ms, even with an unusually large cap.

`tools.timeoutSeconds` (default `120`) limits ordinary tool calls, including [MCP](mcp.md) requests. It does **not** shorten a running shell command. It does bound how long a queued command can wait for an earlier write or command in the same batch, before the shell starts. Hook timeouts, MCP connection timeouts and [LSP timeouts](lsp.md) are separate.

## How a command ends

- A completed command returns combined stdout and stderr followed by `exit code: <n>`.
- On timeout, CodeNinja stops the process tree and returns `error: timed out after <seconds>s` with the **effective** limit, followed by any captured output. There is no exit-code line. Normal [output limits](../README.md#tool-output-truncation) still apply.
- Ctrl+C during the command cancels it and stops the process tree. The tool result is `error: canceled`, not a timeout. Do not rely on partial output on cancellation.

Stopping the process tree does not undo changes or guarantee cleanup of processes that have already detached from it.
