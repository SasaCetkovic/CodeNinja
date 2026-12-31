# Use CodeNinja from an ACP editor

`codeninja acp` speaks [Agent Client Protocol](https://agentclientprotocol.com/protocol/v1/overview) (`protocolVersion` 1, [v1.39.1 schema](https://github.com/agentclientprotocol/agent-client-protocol/blob/schema-v1.39.1/schema/v1/schema.json)) over local stdio, using your CLI settings, provider, tools, hooks and session files. It runs as a local subprocess only (no listener, no editor-side command execution, no interactive slash commands).

## Configure a client

1. Install the CLI, configure a [main profile](model-profiles.md) in user settings, and verify it with `codeninja --restricted --list-profiles`. Pass the profile's required environment variables to the editor, or run `codeninja login` separately for ChatGPT. ACP never opens a browser or reads sign-in input from stdin; don't put tokens in editor args or ACP messages.
2. Add CodeNinja in your user editor config, for example:

   ```json
   {
     "command": "/absolute/path/to/codeninja",
     "args": ["acp", "--restricted", "--mode", "ask", "--profile", "fake"],
     "cwd": "/absolute/path/to/workspace"
   }
   ```

   Replace `fake` (the [smoke test](#offline-smoke-test) profile) with your profile, or omit `--profile fake` for normal profile selection. In Zed's user settings, use `agent_servers` at the project root:

   ```json
   {
     "agent_servers": {
       "CodeNinja": {
         "type": "custom",
         "command": "/absolute/path/to/codeninja",
         "args": ["acp", "--restricted", "--mode", "ask"]
       }
     }
   }
   ```

   If the editor can't start at the project root, set `CODENINJA_PROJECT_ROOT` (otherwise the CLI looks up the nearest `.git`). Open that exact workspace and disable client MCP server forwarding. Any other `cwd` (including a nested directory) is rejected; run one process per project.
3. Start a conversation and send a text prompt (use absolute file paths in restricted mode). Cancel with the client's stop action. To continue in a terminal, close the ACP process first, then run `codeninja --restricted --resume <sessionId>` in the same project.

Targets Linux, macOS and Windows over local pipes. Tests include a scripted client on macOS ARM64 and in-process transports on Windows, not a live editor. Framing is newline-delimited JSON-RPC, unlike LSP `Content-Length` framing or the [one-shot JSONL event stream](jsonl-output.md).

## What the operator authorizes

- Put `acp` first. Allowed flags: `--restricted` or `--trust-project`, `--mode ask|plan|edit`, `--profile NAME`, `--effort LEVEL` and `--harness standard|lean|custom`. Restart to change them. Never let an unreviewed checkout control the executable, args, working directory, user home or environment.
- No interactive trust prompt. Unknown projects use [restricted startup](security.md), and `--restricted` overrides saved grants. Without `--restricted`, a saved grant can enable project configuration, hooks, integrations and shell tools. `--trust-project` trusts the root for this run; never hard-code it for arbitrary projects. Grants added after launch don't apply to a running process, and revoking a saved grant blocks new attachments under it (close existing sessions to stop them). Trusted startup needs Git, Bash and ripgrep ≥15. No tmux panes or Herdr reporting.
- ACP runs locally without a sandbox. `isolated acp`, `acp --isolation docker`, the `minimal` harness and wire requests for an isolation backend are unsupported and must not fall back to local execution. For host isolation, run the [Docker launcher](isolation.md) from a terminal.
- New and resumed sessions default to `ask` unless you pass `--mode` (a saved edit mode won't grant edits). `/edit`, `/config` and similar prompt text go to the model literally. Unsupported: mode or model switching, adding execution roots, permission dialogs, interactive plan approval, automatic goal loops, automatic handoff. Normal tool gating, hook rewrites and rechecks, `UserPromptSubmit` blocking and `Stop` continuations still apply, and trusted integrations can run in `ask` mode.
- `--profile` overrides a loaded session's stored profile; otherwise `session/load` checks the saved main profile instead of your current default. Profile/effort validation, trust-separated storage, usage accounting and eligible [turn checkpoints](undo.md) still apply, and config is checked before model work. ACP can't activate additional roots: if a CLI session has additional directories, remove them in the CLI with `/add-dir remove <path>` before loading it (history still requires separate grants for those directories). Your editor can read the transcript and send prompts under these permissions, so treat it as trusted.

## Protocol contract

Send one UTF-8 JSON-RPC `2.0` object per LF-terminated line (CRLF is fine), with distinct signed 64-bit integer or control-free string IDs for in-flight requests. Messages can interleave across sessions; match responses by `id` and updates by `params.sessionId` and `toolCallId`. Read stdout continuously: if the output queue backs up past 16 MiB, the connection aborts. Input lines cap at 1 MiB and nesting depth 32 (oversized lines are discarded through the next LF).

Unsupported: batches, duplicate JSON keys, delegated filesystem/terminal requests, interactive authentication. `session/new`, `session/load` and `session/prompt` reject unknown parameters and nonempty `_meta` (`{}` or `null` is ok); opaque object or null `_meta` on `initialize`, `clientInfo`, client capability offers and `session/cancel` is ignored. Optional `clientInfo`, its `title`, and the `session`, `subagents`, `plan` and `elicitation` offers may be null. Omit unused `clientCapabilities`, `auth`, `fs` and boolean flags rather than passing null.

| Method | Direction and support |
| --- | --- |
| `initialize` | Client request (once per connection). Send integer `protocolVersion` (`1`–`65535`). For a newer version, CodeNinja ignores the other initialization fields (including v2 `info` and `capabilities`) and returns a v1 response with `protocolVersion: 1`. Continue in v1 or reconnect to initialize explicitly with v1. Disconnect if v1 is unsupported. A v1 request accepts optional `clientInfo` (`name`, `version`, optional `title`) and `clientCapabilities` (booleans `terminal`, `auth.terminal`, `fs.readTextFile`, `fs.writeTextFile`; objects `session`, `subagents`, `plan`, `elicitation`), none of which grant access. Agent advertises `loadSession: true`, `authMethods: []`, and no image, audio or embedded context. |
| `session/new` | Client request: absolute `cwd`, `mcpServers: []`. Omit `additionalDirectories`, `configOptions` and `systemPrompt` (or send `[]`, `[]`, `null`). Creates and locks the session; returns `{ "sessionId": "…" }`. |
| `session/load` | Client request: same fields plus full `sessionId`. Replays visible history via `session/update` without rerunning past tools, then returns `{}`. |
| `session/prompt` | Client request: `sessionId` and `prompt` array of `{ "type": "text", "text": "…" }` or `{ "type": "resource_link", "name": "…", "uri": "…" }`. Adjacent text blocks concatenate directly; resource links become inline JSON refs (type, name, URI only) and aren't opened or fetched (tools still need normal permissions). Annotations are validated but aren't forwarded. Optional `size` is null or a nonnegative signed 64-bit byte count. Blank input, images, audio and embedded resources are unsupported. Returns one result with `stopReason` (`end_turn`, `cancelled`, or `max_tokens` for context overflow) or an error. |
| `session/update` | Agent notification: `user_message_chunk` (replay), `agent_message_chunk` (committed text), `tool_call` (title, kind, `in_progress`), `tool_call_update` (same ID, `completed` or `failed`). Omits reasoning, spinners, ANSI controls, raw exception messages and request arguments. |
| `session/cancel` | Client notification with `sessionId` only (no `id`, no reply). Ignored if unknown or idle. Wait for the prompt's terminal response before sending another. |

Text arrives per committed round (no token streaming); tool updates can arrive earlier. Tool notifications cover root calls only, including a start/finish pair for calls that didn't run and the root call alone for delegated runs. Successful tool output previews cap at 16,384 UTF-16 code units, failed calls return a generic explanation, and the stored session file is the source of truth. On replay, results starting with `error:` or `tool call blocked:` and marked post-tool denials show as failed without exposing the denial text. New sessions retain the resolved MCP operation name. Older sessions can show `McpCall` instead, and unmarked legacy post-tool denials may look like ordinary output. Current transcripts mark where tool output ends. Previews omit appended hook, chat and steering context, and replay shows each steer once as user input. Older results without a boundary may still include appended context. Unmarked legacy prompts are skipped. Reasoning may still be saved for compatible provider replay. Keep editor logs private: file contents, tool results and model replies can contain secrets.

### Example exchange

Send these one at a time, waiting for each response and substituting `<id>` and actual physical paths:

```jsonl
{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{}}}
{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":"/absolute/path/to/workspace","mcpServers":[]}}
{"jsonrpc":"2.0","id":3,"method":"session/prompt","params":{"sessionId":"<id>","prompt":[{"type":"text","text":"Read /absolute/path/to/workspace/README.md and summarize it."}]}}
```

The example provider requests `Read`. The client gets `tool_call`, `tool_call_update`, then:

```jsonl
{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"<id>","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Example project"}}}}
{"jsonrpc":"2.0","id":3,"result":{"stopReason":"end_turn"}}
```

To cancel a running prompt, send `{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"<id>"}}`. Cancellation is cooperative: completed writes and tool results aren't rolled back, and an already delivered response is final. Closing stdin disconnects immediately, cancelling in-flight starts and turns and releasing connections and file locks; don't pipe a prompt and close stdin right away.

### Concurrency and errors

One process supports up to 16 open or opening sessions and one active turn per session (a second prompt on a busy session is rejected, never queued). Concurrent sessions in the same checkout share [native file reservations](architecture.md#native-file-coordination), not claims, chat or agent identities. Shell commands and other processes can still conflict. Opt-in [Verify](verification.md) uses the normal edit-mode permissions and reports the ACP tool kind `execute`; the usual failed-preview redaction applies. There is no `session/close`: close the process to release locks. While locked (even before the first prompt), neither the CLI nor another ACP process can attach.

`session/load` requires an intact root session with a matching file ID and physical workspace in the same trust partition. Unlike `--resume`, it won't repair an interrupted tail or accept ambiguous tool pairs; use [terminal recovery](session-recovery.md) if needed. Failed validation streams no history. On a fresh connection, run `initialize`, then `session/load` instead of `session/new`, and wait for its response before prompting.

| Code | Action |
| --- | --- |
| `-32700`, `-32600`, `-32601`, `-32602` | Fix JSON/framing, request envelope, unsupported method or parameters, respectively. Notifications get no response. |
| `-32000` | Authentication required. Supply credentials outside ACP and restart. |
| `-32010` | Check settings, main profile, prompt variant, harness and effort, then restart. |
| `-32001`, `-32002` | Busy/already attached, or unknown session. Wait, close the other writer, or check project and trust level. |
| `-32003`, `-32004` | Initialize first, or restart after the session limit. |
| `-32005`, `-32006`, `-32007` | Check session integrity/identity, grants and resume policy, or trusted runtime prerequisites. |
| `-32008`, `-32009`, `-32603` | Prompt blocked by hook, failed turn, or internal/storage error. Check policy and provider config; don't blindly retry a tool-bearing turn. |

## Offline smoke test

From a trusted source checkout on macOS or Linux (needs CLI prerequisites and Python 3; no live credentials or editor required):

```sh
dotnet test tests/CodeNinja.Tests -warnaserror --filter FullyQualifiedName~AcpTests
CODENINJA_CMD="$PWD/src/CodeNinja/bin/Debug/net11.0/CodeNinja" \
  python3 -B -m unittest discover -s tests/e2e/harness -p test_acp.py -v
```

[The scripted client](../tests/e2e/harness/test_acp.py) creates a temporary home and workspace with the `fake` profile pointed only at a loopback SSE provider and drives the command above. The standard harness also runs it against the installed package.
