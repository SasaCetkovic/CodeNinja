# MCP servers

CodeNinja connects to configured MCP servers at startup so the model can call their tools. It supports local `stdio` processes and remote Streamable HTTP endpoints. Interactive sessions connect in the background so your prompt appears right away (see [Startup](#startup)).

In [ACP editor sessions](acp.md), only the trusted CLI configuration can start servers. Both `session/new` and `session/load` require `mcpServers: []`; the adapter rejects client-supplied stdio and remote servers. [Restricted startup](security.md) disables all MCP connections.

## Configuration

Define servers under `mcp.servers` in any [CodeNinja settings file](../README.md#settings) (`~/.config/codeninja/settings.json`, `.codeninja/settings.json`, or `.codeninja/settings.local.json`, or their `.jsonc` equivalents). You can also manage them with `codeninja mcp` or `/mcp` (see [Adding and removing servers](#adding-and-removing-servers)).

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

Project `.mcp.json` files are also supported using a top-level `mcpServers` object:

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

- `type` is `stdio` or `http` (defaults to `http` when `url` is set, otherwise `stdio`).
- `stdio` servers need `command` (plus optional `args` and `env`) and run from the project root.
- `http` servers need an absolute `http` or `https` `url` (plus optional `headers`).
- `tools` filters raw tool names with `allow` and `deny` lists (exact, case-sensitive matches; no wildcards). Omit `allow` for all tools, set `allow: []` for none; `deny` always wins.
- `access` overrides every tool on the server with `read`, `write`, or `exec` (see [Permissions and security](#permissions-and-security)).
- `mcp.connectTimeout` sets the startup timeout per server in seconds (default `10`).

Any `${VAR}` reference in `command`, `args`, `env` values, `url`, or `headers` values expands from CodeNinja's environment. If a variable isn't set, CodeNinja skips that server with a warning and loads the rest.

### Layering and `.mcp.json`

Settings merge from user to project to local to CLI, with project `.mcp.json` taking precedence over all of them. Matching server names (case-insensitive) replace the whole definition rather than merging fields, keeping the lowest layer's spelling (`GitHub` in `.mcp.json` over user `github` produces `mcp__github__*`). Two servers in the same file whose names differ only in case fail validation.

Unknown keys fail validation in settings files, while `.mcp.json` skips any server with an unrecognized key (with a warning) so the other servers still load. A skipped `.mcp.json` server does not fall back to a lower layer.

## On-demand discovery

`mcp.exposure` controls the schemas CodeNinja sends to the model. The default, `direct`, sends each eligible operation as a separate tool. With many operations you can opt into a smaller, fixed tool list:

```json
{ "mcp": { "exposure": "discovery" } }
```

Set this alongside `servers` in a settings file, or use `/config set mcp.exposure discovery`. Restart to apply the change. To opt out, set `direct` and restart. These are the only accepted values. This setting does not change how servers connect or how often CodeNinja requests their tools.

With `discovery`, two tools replace **all** MCP operation schemas. If no operations are available, neither tool appears. For example, with a remote `search` operation the model might use these calls:

| Tool | Arguments | Result |
|---|---|---|
| `McpDiscover` | `{"query":"search","limit":5}` | A `matches` array with aliases, access levels and short descriptions. |
| `McpDiscover` | `{"alias":"mcp__remote__search"}` | The full description, access level and `inputSchema` for one operation. |
| `McpCall` | `{"alias":"mcp__remote__search","arguments":{"query":"release notes"}}` | The operation's ordinary result, assuming this input matches its schema. |

- Search is a local, case-insensitive substring match against aliases, raw tool and server names, and descriptions. Omit `query` to browse. Results are ordered by canonical alias (ordinal); `limit` defaults to 10 and accepts 1–20. Start at offset 0. If `nextOffset` appears, pass it as `offset` with the same query to continue.
- Use `alias` alone for exact lookup. Copy it verbatim, including capitalization and any collision or length suffix. Missing or excluded aliases give the same `unknown MCP alias` error without contacting a server. Send `arguments` as an object, even for an operation with no arguments (`{}`). A lookup is optional if the model already knows the schema.
- Search and lookup do not change the next request's tool list. `/context` counts just the two schemas in **MCP discovery**; the returned text, including any requested schema, counts as history. Large results are subject to the usual truncation and spill limits.
- Discovery uses the filtered snapshot, not connection settings. CodeNinja does not include headers, environment values or transport details. As with direct tools, descriptions, schemas and results are supplied by the servers; use servers you trust.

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
| `mcp` or `mcp list` | Lists servers configured for the next start, with type, target, and source layer. |
| `mcp add <name> --url <url> [--header "Name: value"]...` | Adds an HTTP server. |
| `mcp add <name> [--env NAME=value]... -- <command> [<arg>...]` | Adds a stdio server. Everything after `--` is the command and its arguments. |
| `mcp remove <name>` | Removes a server (case-insensitive match). |

`add` and `remove` edit your user settings file by default. Pass `--project` or `--local` before `--` to edit `.codeninja/settings.json` or `.codeninja/settings.local.json` (or `.jsonc` if present). `.mcp.json` and `.claude` files are never modified.

- Names for `add` can only contain ASCII letters, digits, `_`, and `-`.
- Quote `${VAR}` arguments in your shell (like `'TOKEN=${TOKEN}'`) so the shell doesn't expand them first.
- `add` won't overwrite an existing server in the same file; remove it first to replace it. Edit `access` and `tools` directly in the settings file, and set `mcp.connectTimeout` there or with `/config`.
- Changes apply from the next start, including when run via `/mcp`. If `.mcp.json` or another layer overrides the same name, CodeNinja prints a note on stderr.
- Invalid settings files are never overwritten, and existing keys and comments stay intact. Header and env values are never printed in error messages.

`codeninja mcp` exits `0` on success, `2` for usage errors, and `1` for file, validation, or conflict errors. `/mcp` parses shell-style quotes without expanding variables and sends nothing to the model.

## Startup

In interactive sessions, MCP servers connect in parallel in the background so your prompt appears right away; your first turn (or any command that needs tools) waits until they finish. One-shot (`-p`) and CLI `--resume` runs connect all servers before starting.

If a server fails or times out, CodeNinja warns on stderr and keeps healthy servers usable. Interactive sessions hold startup warnings until you aren't typing at the prompt. If you exit while servers are still connecting, pending connections are canceled.

## Permissions and security

MCP operations have canonical aliases of the form `mcp__<server>__<tool>`. Unsupported characters are replaced; collisions and names over 64 characters get a hash suffix. In both exposure modes, CodeNinja validates the operation's schema, checks its mode, runs `PreToolUse` and `PostToolUse` hooks, and applies the same timeouts and output limits. If a pre-hook changes the input, CodeNinja repeats validation and permission checks before calling the server.

- Restricted projects and nonstandard harness presets disable MCP, including the discovery tools. In both modes, a CodeNinja sub-agent with a `tools` allowlist gets only operations whose **canonical aliases** are listed. Naming a wrapper grants no operations. For example, `tools: [mcp__remote__search]` permits discovery and invocation of that operation alone, subject to the mode gate. A fork still inherits committed conversation history, which may contain a parent's earlier results.
- `McpDiscover` is a local read with its own hook identity. A resolved `McpCall` goes through the same checks **once**, under the operation alias and with its inner arguments. Match hooks on the alias, not `McpCall`. A malformed envelope or unknown alias has no resolved operation and runs no operation hooks.
- The alias identifies the operation in activity, the `tool` field of hook and loop diagnostics, debug completion logs and [JSONL `toolCall` events](jsonl-output.md#field-details). There is no second wrapper event. The model transcript retains the original `McpCall` and one result with its original call ID. The server receives the raw operation name.
- Tools with `annotations.readOnlyHint: true` get `read` access; everything else defaults to `exec`. The legacy server-level `readOnlyHint` setting is ignored.
- Set `"access"` to `read`, `write`, or `exec` on a server to override all of its tools (unknown values fall back to `exec`).
- `read` tools run in `ask`, `plan`, and `edit` modes; `exec` tools (and `write` tools without path metadata) only run in `edit` mode.
- Keep tokens in `${VAR}` environment variables rather than plain config files. CodeNinja omits transport error details and raw stdio stderr from logs and diagnostics so secrets don't leak.

## Limitations

- Tool lists are discovered once and frozen for the lifetime of a REPL session, including across profile switches, `/resume`, `/clear`, `/handoff`, and `tools/list_changed` notifications. Restart CodeNinja (or run `codeninja --resume`) to reload servers and tools.
- No hot reload, automatic reconnect, built-in OAuth, sampling, elicitation, or roots capabilities.
- Non-text tool outputs (images, audio, and binary resources) are omitted from context and hooks.
- If a server's transport drops or its stdio process exits, that server stays unavailable for the rest of the session. Transient HTTP or protocol errors, timeouts, and cancellations don't take a server offline.
