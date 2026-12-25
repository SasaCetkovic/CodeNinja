# MCP servers

CodeNinja connects to configured MCP servers when a REPL starts and exposes their discovered tools to the model. Both local stdio processes and remote Streamable HTTP endpoints are supported. A new interactive session connects them in the background: its prompt appears at once, and the first turn waits for them (see [Startup](#startup)).

Configure servers in a [CodeNinja settings file](../README.md#settings): `settings.json` in `$XDG_CONFIG_HOME/codeninja` (default `~/.config/codeninja`) or the project's `.codeninja/`, or `settings.local.json` in `.codeninja/`. In each layer a `.jsonc` file takes the place of its `.json` sibling. Both extensions allow `//` and `/* ... */` comments, but not trailing commas:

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

To add or remove a server without editing JSON, use `codeninja mcp` or `/mcp` in the REPL (see [Adding and removing servers](#adding-and-removing-servers)).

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

Ordinary settings layers merge from user to project to project local to CLI. Servers replace as complete definitions by name; fields from a replaced definition are not retained. Project `.mcp.json` is applied after every settings layer, so for a matching name it wins over user, project, project local and CLI definitions; names match case-insensitively, and other layered servers remain. A case-only override takes the higher layer's definition but keeps the spelling from the lowest layer that defines the name, and model-facing aliases, MCP startup warnings and `mcp` diagnostics records use that spelling: `GitHub` in `.mcp.json` replacing user `github` yields `mcp__github__*`. Set the timeout in ordinary settings; omitting it in a higher layer retains the lower-layer value.

`type` is `stdio` or `http`. When omitted, a definition with `url` uses HTTP; otherwise it uses stdio. Stdio requires `command` and runs in the project root, so relative arguments such as `server.py` resolve there. HTTP requires an absolute `http` or `https` URL. `${VAR}` references expand from the CodeNinja process environment in command, arguments, environment values, URL and header values. A missing variable skips that server and reports the server and variable names. Transport errors and untrusted server stderr payloads are omitted from diagnostics to avoid exposing secrets. Stderr output from a stdio server is recorded only as a `server-stderr` diagnostics record naming the server, at most once per server per session log; interactive `/resume` into another session, and the fresh session that `/clear` or `/handoff` starts, allow one more record in that session's log.

`mcp.connectTimeout` is a positive integer in seconds, default 10. Each server has one startup budget covering connection, initialization and all tool discovery pages. Servers start concurrently. Failed, invalid, missing-variable and timed-out servers warn on stderr and contribute no tools; healthy peers remain usable. Malformed configuration JSON, unknown keys and incorrect document value types follow the strict settings error behavior, with one exception: a `.mcp.json` server entry with a key CodeNinja does not recognize (for example one written for another tool) is skipped with a warning naming the server and key, and the other servers still load. A skipped `.mcp.json` server is absent: a same-name definition from a lower settings layer does not take its place. If the exact same name appears again later in the file as a valid definition, that definition is used. Server names that differ only in letter case (for example `GitHub` and `github`) within one `.mcp.json` `mcpServers` object, or within one settings `mcp.servers` object, are a settings validation error; in `.mcp.json` this applies even when one of them would be skipped. Case-only overrides between layers, including `.mcp.json`, are unaffected. Server names, `${VAR}` names, env and header names, `tools` keys and unknown MCP keys shown in these warnings, in `mcp` diagnostics records and in settings errors, and the `.mcp.json` file path shown in the skip warning and in the `file` field of its `mcp` diagnostics record, have line endings replaced with a space and control and Unicode format characters (such as bidi controls and zero-width characters) replaced with `_`; stored names and tool aliases are unchanged. These labels are lossy, so distinct names can share a label, and look-alike characters outside those two categories are not changed. Cancellation aborts startup and releases connected clients.

Filters match raw server tool names by literal, case-sensitive ordinal equality. Missing `allow` permits all tools, `allow: []` permits none, and `deny` always wins. Patterns and wildcards are not expanded. Names exposed to the model follow `mcp__<server>__<tool>`, replace characters outside ASCII letters, digits, underscores and hyphens, and are at most 64 characters. Colliding or truncated aliases receive deterministic hash suffixes while invocations retain the original server tool identity.

The complete tool list is canonicalized, sorted and frozen for the lifetime of one REPL instance. Turns, profile switches, interactive `/resume`, the fresh session that `/clear` or `/handoff` starts and server `tools/list_changed` notifications keep that snapshot. A fresh CLI `--resume` starts a new REPL and discovers tools again. Connections remain owned until the REPL is disposed, including cleanup after startup cancellation or constructor failure. There is no hot reload or reconnect.

CodeNinja uses ModelContextProtocol 2.4.0 with its default version negotiation: discovery prefers `2026-07-28` and falls back to initialization at `2025-11-25` for older servers. It advertises no sampling, elicitation or roots capabilities; requests for those methods receive JSON-RPC method-not-found (`-32601`). A discovered tool with `annotations.readOnlyHint: true` receives `read` access; false or absent annotations receive `exec`. A server's `access` setting overrides all its tools with `read`, `write` or `exec`; unknown values conservatively use `exec`. The legacy server setting `readOnlyHint` does not grant read access. Read tools run in ask, plan and edit modes. Exec tools and write tools without path metadata run only in edit mode. The same frozen tool catalog is exposed in every mode.

MCP calls use the shared tool pipeline: argument validation, mode gating, matching PreToolUse hooks, validation and gating of hook-rewritten input, the ordinary tool timeout and cancellation policy, output limits and PostToolUse hooks. The server receives its original raw tool name and the validated arguments. PostToolUse hooks and subsequent model requests receive converted text: text blocks are joined with newlines, structured content is rendered as JSON, images become `[image omitted]`, audio becomes `[audio omitted]`, and binary resources become `[binary resource omitted]`. Text resources retain their URI and text; resource links retain their title or name, URI and description. Empty success returns empty text. Tool results with `isError: true` always begin with `error:`, including empty errors.

A server is marked unavailable only on a transport-level failure: a closed transport, an I/O failure, an HTTP connection failure without a status code, or a completed client (for example an exited stdio process). That call and every later call to the server return exactly `error: server unavailable` without being sent. Its tools remain in the frozen catalog and the session stays usable. Any other call failure, such as an HTTP POST that completes without a JSON-RPC reply, returns exactly `error: MCP call failed` and does not mark the server unavailable, so later calls are still sent. An HTTP server that dies mid-call therefore returns `error: MCP call failed` for the interrupted call and `error: server unavailable` once a later call cannot connect. Remote JSON-RPC errors return `error: remote protocol error (<code>)` without marking a healthy server unavailable. HTTP error responses from a still-open session return `error: HTTP status <code>` and permit later calls; malformed results return `error: invalid MCP result`. Caller cancellation and tool timeouts retain the ordinary canceled and timed-out results and allow subsequent healthy calls. Transport exception details are omitted to avoid exposing secrets. There is no reconnect or OAuth setup.

## Startup

A one-shot run (`-p`) and a command-line `--resume` connect every server before the session starts, and their warnings go to stderr as they happen. A new interactive session does not wait: the servers connect on the thread pool alongside the repository map and the skill and agent catalogs, under the same `mcp.connectTimeout`, while the prompt is already shown. The first prompt, skill command or wake turn that needs the session's parts waits for that load (printing `connecting MCP servers…` once when it has to wait while the servers still connect, else `loading repository map…`), and its request then carries the servers' tools; the built-in commands that need nothing from the load run without waiting. The warnings of servers that failed are kept and printed to stderr before the next prompt is drawn, when a turn waits for the load, or when the session ends at the prompt, never over a prompt being typed. A session with no servers configured connects nothing in the background. Ending the session while the servers still connect (`/exit`, Ctrl+D, Ctrl+C at the prompt) cancels the connect, which releases the clients it made, and releases any connections the load had not yet adopted.

## Adding and removing servers

`codeninja mcp` and the REPL command `/mcp` take the same arguments:

| Command | What it does |
|---|---|
| `mcp` or `mcp list` | One row per server the next start configures (user, project and local settings merged, then `.mcp.json` over them), sorted by name: the name as the loader spells it, the type, the URL or the command line, and the file whose definition applies, `(user)`, `(project)`, `(local)` or `(.mcp.json)`. The type is `type`, or `http` when it is omitted and `url` is set, else `stdio`. In the command line, an argument is shown as a POSIX shell reads it back: as it is when it is not empty and holds only ASCII letters, digits and `_ @ % + = : , . / -`, else in single quotes, each `'` in it written as `'\''` (so `$HOME`, `*` and `a;b` are quoted too). With no server: `No MCP servers configured.` A `.mcp.json` server skipped for an unknown key gets no row, and the skip warning a session start prints goes to stderr. |
| `mcp add <name> --url <url> [--header "<Name>: <value>"]...` | Adds `{"type":"http","url":…}` as `mcp.servers.<name>`, with `headers` when `--header` is given. |
| `mcp add <name> [--env <NAME>=<value>]... -- <command> [<arg>...]` | Adds `{"type":"stdio","command":…}`, with `args` when there are arguments and `env` when `--env` is given. Every word after `--` belongs to the command, including words that start with `-` or `@`. |
| `mcp remove <name>` | Removes the server, its name matched ignoring case, then `servers` and `mcp` when they are left empty. |

`add` and `remove` change the user file unless `--project` or `--local` selects a [project layer](../README.md#settings) before `--`; both together is a usage error. They edit the layer's `.jsonc` file if present, otherwise its `.json` file.

`add` checks its arguments before anything is read or written:

- The name comes before `--` and holds only ASCII letters, digits, `_` and `-`, the characters of
  `mcp__<server>__<tool>` names, so the server's tool names show it unchanged, unless the alias passes 64 characters.
  `remove` accepts any name, since a hand-written one may hold others.
- Exactly one of `--url` and a command after `--`. `--header` needs `--url`, and `--env` needs a command.
- A URL without `${` must be an absolute `http` or `https` URL; one with a `${VAR}` reference is checked when the
  server starts.
- A header is `Name: value`, name and value trimmed; an env variable is `NAME=value`. A header name given twice (in any
  letter case) or an env name given twice is refused.

`${VAR}` references are written as typed and expand when the server starts, as in a hand-written definition; quote them in a shell (`--env 'TOKEN=${TOKEN}'`) so the shell does not expand them first. A usage error prints one line naming the problem, never a header or env value (a stray word before `--` is not echoed, since it may be part of an unquoted header), and changes nothing.

`add` refuses a name the target file already defines in any letter case: `cannot add btt: already defined in <path>; remove it first`. An existing definition is never edited in place, so to change one, remove it and add it again; `access`, `tools` and `readOnlyHint` are left to the files, and `mcp.connectTimeout` to `/config`. `remove` of a name the target does not define prints `cannot remove btt: not defined in <path>`, followed by `; defined in <path>` for each other file that does (the user, project and local settings files, then `.mcp.json`, also when it skips its server of that name).

As with `/config`, an invalid target is never written. Every other key is kept, and `mcp`, `servers` and server names match ignoring case. Edits preserve comments and formatting on unaffected content in commented files. Files without comments get a 2-space indent and a trailing newline. The new content must pass validation in a temporary file that then replaces the target, keeping its file mode. A missing file is created as `.json`, along with its folder. On any failure the file is unchanged, and one line says why. `.mcp.json` and `.claude` files are never written.

On success, stdout gets `Added MCP server <name> to <path>. Applies from the next start.` or `Removed MCP server <name> from <path>. Applies from the next start.` When another file decides the name at the next start, stderr gets a note. `note: <path> also defines <name>, and its definition applies.` names a `.mcp.json` that defines the name validly, else after `add` the highest settings file above the target that defines it, and after `remove` the highest other settings file that still does. `note: <path> skips its own <name> for an unknown key, so no <name> is configured.` names a `.mcp.json` whose server of that name is skipped, which leaves the name unconfigured whatever the settings files say.

`codeninja mcp` writes the missing user settings file with the defaults first, as `profiles list` does, then makes its change. It needs no `git`, `bash` or `rg`, and starts no session, MCP server or model request. Exit codes: 0 on success, 2 for a usage error, 1 when the change cannot be made or a file cannot be read, written or validated (a list prints that file's settings error).

`/mcp` splits its arguments into words as a POSIX shell does, without expanding anything: `'…'` is literal, `"…"` honours `\"`, `\\`, `\$` and `` \` ``, and an unquoted `\` escapes the next character, so `/mcp add btt --url 'http://127.0.0.1:64832/mcp'` works as typed. An unterminated quote, or any other usage error, also prints the `/mcp` usage line; `/mcp --help` prints the command's help. `/mcp` runs while the session is still loading, and sends nothing to the model, the transcript or the session file. The running session's tool catalog stays frozen: a server added or removed takes effect from the next start, and nothing is connected, reconnected or added in between.
