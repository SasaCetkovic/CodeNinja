# MCP servers

CodeNinja connects to local (`stdio`) and remote (Streamable HTTP) MCP servers at startup so the model can use their tools. Interactive sessions connect in the background (see [Startup](#startup)).

In [ACP editor sessions](acp.md), only the trusted CLI configuration can start servers: `session/new` and `session/load` require `mcpServers: []`, and client-supplied servers are rejected. [Restricted startup](security.md) disables all MCP connections.

## Configuration

Define servers under `mcp.servers` in any [CodeNinja settings file](../README.md#settings) (`~/.config/codeninja/settings.json`, `.codeninja/settings.json`, `.codeninja/settings.local.json`, or their `.jsonc` equivalents), or manage them with `codeninja mcp` or `/mcp` (see [Adding and removing servers](#adding-and-removing-servers)).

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

Project `.mcp.json` files work too, using a top-level `mcpServers` object:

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

### Server fields

- `type`: `stdio` or `http` (defaults to `http` if `url` is set, otherwise `stdio`).
- `stdio` servers need `command` (optional `args`, `env`) and run from the project root.
- `http` servers need an absolute `http` or `https` `url` (optional `headers`).
- `tools`: exact, case-sensitive `allow` and `deny` lists on raw tool names (no wildcards). Omit `allow` for all tools, or set `allow: []` for none; `deny` always wins.
- `access`: sets `read`, `write`, or `exec` for every tool on the server (see [Permissions and security](#permissions-and-security)).
- `mcp.connectTimeout`: per-server startup timeout in seconds (default `10`).

`${VAR}` in `command`, `args`, `url`, and `env` or `headers` values expands from CodeNinja's environment. If a variable isn't set, CodeNinja warns and skips that server while loading the rest.

### Layering and `.mcp.json`

Settings merge from user, project, local, and CLI, with project `.mcp.json` taking precedence. Matching server names (case-insensitive) replace the whole definition instead of merging fields, keeping the lowest layer's spelling (`GitHub` in `.mcp.json` over user `github` produces `mcp__github__*`). Duplicate names in the same file that differ only in case fail validation.

Unknown keys fail validation in settings files. In `.mcp.json`, a server with an unknown key is skipped with a warning (without falling back to a lower layer) so the rest still load.

## On-demand discovery

`mcp.exposure` defaults to `direct`, sending each MCP tool with its own schema. If you have many tools, switch to `discovery` to send just two tools instead:

```json
{ "mcp": { "exposure": "discovery" } }
```

Set it in a settings file or run `/config mcp.exposure discovery`, then restart (`/config mcp.exposure direct` switches back; those are the only valid values). Servers still connect and load their tool lists the same way.

With `discovery`, `McpDiscover` and `McpCall` replace all individual MCP tool schemas (if no MCP tools are available, neither appears). For example, to find and run a `search` tool on `remote`:

| Tool | Arguments | Result |
|---|---|---|
| `McpDiscover` | `{"query":"search","limit":5}` | Matching aliases, access levels, and short descriptions (`matches`). |
| `McpDiscover` | `{"alias":"mcp__remote__search"}` | Full description, access level, and `inputSchema` for one tool. |
| `McpCall` | `{"alias":"mcp__remote__search","arguments":{"query":"release notes"}}` | The tool's normal result. |

- `McpDiscover` searches locally (case-insensitive substring match over aliases, server/tool names, and descriptions; omitting `query` browses) or looks up an exact `alias`. Missing and excluded aliases both return `unknown MCP alias` without contacting a server.
- Searching never adds schemas to the tool list. `/context` counts only the two wrapper schemas under **MCP discovery**; returned text and schemas count as history and follow the usual truncation limits.
- Discovery exposes only the filtered tool list, never headers, environment values, or transport settings. As with direct tools, servers supply their own descriptions, schemas, and results, so only use servers you trust.

## Adding and removing servers

`codeninja mcp` and `/mcp` in the REPL take the same arguments:

```bash
codeninja mcp list
codeninja mcp add remote --url https://example.com/mcp --header 'Authorization: Bearer ${MCP_TOKEN}'
codeninja mcp add local --env 'TOKEN=${SERVER_TOKEN}' -- npx -y @scope/server /tmp
codeninja mcp remove local
```

| Command | What it does |
|---|---|
| `mcp` or `mcp list` | Lists servers configured for the next start (type, target, source layer). |
| `mcp add <name> --url <url> [--header "Name: value"]...` | Adds an HTTP server. |
| `mcp add <name> [--env NAME=value]... -- <command> [<arg>...]` | Adds a stdio server (everything after `--` is the command and arguments). |
| `mcp remove <name>` | Removes a server (case-insensitive). |

`add` and `remove` edit your user settings file by default. Pass `--project` or `--local` before `--` to edit `.codeninja/settings.json` or `.codeninja/settings.local.json` (or `.jsonc` if present). `.mcp.json` and `.claude` files are never modified.

- Names for `add` allow ASCII letters, digits, `_`, and `-`.
- Quote `${VAR}` arguments in your shell (like `'TOKEN=${TOKEN}'`) so the shell doesn't expand them first.
- `add` won't overwrite an existing server in the same file; remove it first. Edit `access` and `tools` directly in the settings file, and set `mcp.connectTimeout` there or via `/config`.
- Changes take effect on the next start, including from `/mcp`. If `.mcp.json` or another layer overrides the name, CodeNinja prints a note on stderr.
- Invalid settings files are never overwritten, existing keys and comments stay intact, and header or env values are never printed in error messages.

`codeninja mcp` exits `0` on success, `2` for usage errors, and `1` for file, validation, or conflict errors. `/mcp` parses shell-style quotes without expanding variables and sends nothing to the model.

## Startup

In interactive sessions, servers connect in parallel in the background so your prompt appears right away; your first turn (or any command that needs tools) waits for them to finish. One-shot (`-p`) and CLI `--resume` runs connect all servers before starting.

If a server fails or times out, CodeNinja warns on stderr and keeps healthy servers usable. Interactive sessions hold startup warnings until you aren't typing, and cancel pending connections if you exit before they finish.

## Permissions and security

MCP tools get canonical aliases of the form `mcp__<server>__<tool>` (unsupported characters are replaced; collisions and names over 64 characters get a hash suffix). Both `direct` and `discovery` modes enforce the same schema validation, mode checks, `PreToolUse`/`PostToolUse` hooks, timeouts, and output limits. If a pre-hook edits the input, validation and permission checks run again.

- Restricted projects and nonstandard harness presets disable MCP, including discovery tools.
- Sub-agent `tools` allowlists match canonical aliases (for example, `tools: [mcp__remote__search]` allows discovering and calling only that tool, subject to the current mode). Naming a wrapper grants no MCP tools. A fork still inherits committed conversation history, which may contain a parent's earlier results.
- Match hooks on the tool alias, not `McpCall`; `McpDiscover` runs as a local read with its own hook identity, and malformed `McpCall` calls and unknown aliases run no tool hooks. Activity, hooks, diagnostics, and [JSONL `toolCall` events](jsonl-output.md#field-details) all report the alias, with no separate wrapper event.
- Tools with `annotations.readOnlyHint: true` get `read` access; everything else defaults to `exec` (the legacy server-level `readOnlyHint` is ignored). A server's `access` setting overrides this for all its tools (unknown values fall back to `exec`).
- `read` tools run in `ask`, `plan`, and `edit` modes; `exec` tools (and `write` tools without path metadata) only run in `edit` mode.
- Keep tokens in `${VAR}` environment variables rather than plain config files. CodeNinja omits transport error details and raw stdio stderr from logs and diagnostics so secrets don't leak.

## Limitations

- Tool lists are loaded once at startup and stay fixed for the REPL session, including across profile switches, `/resume`, `/clear`, `/handoff`, and `tools/list_changed` notifications. Restart CodeNinja (or run `codeninja --resume`) to reload them.
- Not supported: hot reload, automatic reconnect, built-in OAuth, sampling, elicitation, and roots.
- CodeNinja appends `structuredContent` as compact JSON unless it exactly matches a text block already in the result. Differences in whitespace or property order count as distinct text.
- Non-text tool outputs (images, audio, and binary resources) are omitted from context and hooks.
- If a server's connection drops or its stdio process exits, it stays unavailable for the rest of the session. Transient HTTP or protocol errors, timeouts, and cancellations don't take a server offline.
