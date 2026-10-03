# MCP servers

CodeNinja connects to configured MCP servers when a REPL starts and exposes their discovered tools to the model. Both local stdio processes and remote Streamable HTTP endpoints are supported.

Configure user servers in `$XDG_CONFIG_HOME/codeninja/settings.json` (default `~/.config/codeninja/settings.json`), or in the project's `.codeninja/settings.json` and `.codeninja/settings.local.json`:

```json
{
  "mcp": {
    "connectTimeout": 10,
    "servers": {
      "local": {
        "type": "stdio",
        "command": "node",
        "args": ["server.js", "${SERVER_ARGUMENT}"],
        "env": { "SERVER_TOKEN": "${SERVER_TOKEN}" }
      },
      "remote": {
        "type": "http",
        "url": "https://example.com/mcp",
        "headers": { "Authorization": "Bearer ${MCP_TOKEN}" },
        "tools": { "allow": ["search", "fetch"], "deny": ["fetch"] }
      }
    }
  }
}
```

Native project `.mcp.json` files use `mcpServers`:

```json
{
  "mcpServers": {
    "local": {
      "type": "stdio",
      "command": "python3",
      "args": ["server.py"]
    }
  }
}
```

Ordinary settings layers merge from user to project to project local to CLI. Servers replace as complete definitions by name; fields from a replaced definition are not retained. Project `.mcp.json` is applied after every settings layer, so for a matching name it wins over user, project, project local (`.codeninja/settings.local.json`) and CLI definitions; names match case-insensitively, and other layered servers remain. A case-only override takes the higher layer's definition but keeps the spelling from the lowest layer that defines the name, and model-facing aliases, MCP startup warnings and `mcp` diagnostics records use that spelling: `GitHub` in `.mcp.json` replacing user `github` yields `mcp__github__*`. Set the timeout in ordinary settings; omitting it in a higher layer retains the lower-layer value.

`type` is `stdio` or `http`. When omitted, a definition with `url` uses HTTP; otherwise it uses stdio. Stdio requires `command` and runs in the project root, so relative arguments such as `server.py` resolve there. HTTP requires an absolute `http` or `https` URL. `${VAR}` references expand from the CodeNinja process environment in command, arguments, environment values, URL and header values. A missing variable skips that server and reports the server and variable names. Transport errors and untrusted server stderr payloads are omitted from diagnostics to avoid exposing secrets. Stderr output from a stdio server is recorded only as a `server-stderr` diagnostics record naming the server, at most once per server per session log; interactive `/resume` into another session allows one more record in that session's log.

`mcp.connectTimeout` is a positive integer in seconds, default **10**. Each server has one startup budget covering connection, initialization and all tool discovery pages. Servers start concurrently. Failed, invalid, missing-variable and timed-out servers warn on stderr and contribute no tools; healthy peers remain usable. Malformed configuration JSON, unknown keys and incorrect document value types follow the strict settings error behavior, with one exception: a `.mcp.json` server entry with a key CodeNinja does not recognize (for example one written for another tool) is skipped with a warning naming the server and key, and the other servers still load. A skipped `.mcp.json` server is absent: a same-name definition from a lower settings layer does not take its place. If the exact same name appears again later in the file as a valid definition, that definition is used. Server names that differ only in letter case (for example `GitHub` and `github`) within one `.mcp.json` `mcpServers` object, or within one settings `mcp.servers` object, are a settings validation error; in `.mcp.json` this applies even when one of them would be skipped. Case-only overrides between layers, including `.mcp.json`, are unaffected. Server names, `${VAR}` names, env and header names, `tools` keys and unknown MCP keys shown in these warnings, in `mcp` diagnostics records and in settings errors, and the `.mcp.json` file path shown in the skip warning and in the `file` field of its `mcp` diagnostics record, have line endings replaced with a space and control and Unicode format characters (such as bidi controls and zero-width characters) replaced with `_`; stored names and tool aliases are unchanged. These labels are lossy, so distinct names can share a label, and look-alike characters outside those two categories are not changed. Cancellation aborts startup and releases connected clients.

Filters match **raw server tool names with literal, case-sensitive ordinal membership**. Missing `allow` permits all tools, `allow: []` permits none, and `deny` always wins. Patterns and wildcards are not expanded. Names exposed to the model follow `mcp__<server>__<tool>`, replace characters outside ASCII letters, digits, underscores and hyphens, and are at most 64 characters. Colliding or truncated aliases receive deterministic hash suffixes while invocations retain the original server tool identity.

The complete tool list is canonicalized, sorted and frozen for the lifetime of one REPL instance. Turns, profile switches, interactive `/resume` and server `tools/list_changed` notifications keep that snapshot. A fresh CLI `--resume` starts a new REPL and discovers tools again. Connections remain owned until the REPL is disposed, including cleanup after startup cancellation or constructor failure. There is no hot reload or reconnect.

CodeNinja uses ModelContextProtocol **2.2.0** with its default version negotiation: discovery prefers `2026-07-28` and falls back to initialization at `2025-11-25` for older servers. It advertises no sampling, elicitation or roots capabilities; requests for those methods receive JSON-RPC method-not-found (`-32601`). A discovered tool with `annotations.readOnlyHint: true` receives `read` access; false or absent annotations receive `exec`. A server's `access` setting overrides all its tools with `read`, `write` or `exec`; unknown values conservatively use `exec`. The legacy server setting `readOnlyHint` does not grant read access. Read tools run in ask, plan and edit modes. Exec tools and write tools without path metadata run only in edit mode. The same frozen tool catalog is exposed in every mode.

MCP calls use the shared tool pipeline: argument validation, mode gating, matching PreToolUse hooks, validation and gating of hook-rewritten input, the ordinary tool timeout and cancellation policy, output limits and PostToolUse hooks. The server receives its original raw tool name and the validated arguments. PostToolUse hooks and subsequent model requests receive converted text: text blocks are joined with newlines, structured content is rendered as JSON, images become `[image omitted]`, audio becomes `[audio omitted]`, and binary resources become `[binary resource omitted]`. Text resources retain their URI and text; resource links retain their title or name, URI and description. Empty success returns empty text. Tool results with `isError: true` always begin with `error:`, including empty errors.

A server is marked unavailable only on a transport-level failure: a closed transport, an I/O failure, an HTTP connection failure without a status code, or a completed client (for example an exited stdio process). That call and every later call to the server return exactly `error: server unavailable` without being sent. Its tools remain in the frozen catalog and the session stays usable. Any other call failure, such as an HTTP POST that completes without a JSON-RPC reply, returns exactly `error: MCP call failed` and does not mark the server unavailable, so later calls are still sent. An HTTP server that dies mid-call therefore returns `error: MCP call failed` for the interrupted call and `error: server unavailable` once a later call cannot connect. Remote JSON-RPC errors return `error: remote protocol error (<code>)` without marking a healthy server unavailable. HTTP error responses from a still-open session return `error: HTTP status <code>` and permit later calls; malformed results return `error: invalid MCP result`. Caller cancellation and tool timeouts retain the ordinary cancelled and timed-out results and allow subsequent healthy calls. Transport exception details are omitted to avoid exposing secrets. There is no reconnect or OAuth setup.
