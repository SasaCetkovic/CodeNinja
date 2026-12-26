# Use CodeNinja from an ACP editor

`codeninja acp` serves [Agent Client Protocol](https://agentclientprotocol.com/protocol/v1/overview) **protocolVersion 1** over local stdio. The supported subset below targets the [v1.39.1 schema](https://github.com/agentclientprotocol/agent-client-protocol/blob/schema-v1.39.1/schema/v1/schema.json). It uses the CLI's settings, provider, tools, hooks and session files. It does not start a listener, ask the editor to execute commands or expose the interactive command interpreter.

## Configure a client

1. Install the CLI and configure a [main profile](model-profiles.md) in your private user settings. Check `codeninja --restricted --list-profiles` in a terminal. Give the editor process access to the profile's required environment variables, or run `codeninja login` separately for ChatGPT. Don't put tokens in editor arguments or ACP messages. The adapter never opens a browser or reads a sign-in answer from stdin.
2. In your **user-controlled** editor configuration, register an external ACP agent. For example, with a client accepting a command, argument vector and working directory:

   ```json
   {
     "command": "/absolute/path/to/codeninja",
     "args": ["acp", "--restricted", "--mode", "ask", "--profile", "fake"],
     "cwd": "/absolute/path/to/workspace"
   }
   ```

   `fake` is the [smoke test](#offline-smoke-test) profile, not a shipped model. Replace it with your profile or omit `--profile fake` to use normal profile selection. In Zed's user settings, use `agent_servers` and launch in the project root, for example:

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

   Set `CODENINJA_PROJECT_ROOT` in the operator's environment if the editor cannot start the process at the intended root. The CLI uses its normal nearest `.git` marker lookup. Open that **exact** workspace in the editor and disable forwarding client MCP servers. The adapter rejects a different `cwd`, including a nested directory. Start a separate process for another project.
3. Create a new conversation and send a text prompt. In restricted mode supply absolute paths for files to inspect. To cancel, use the client's stop action. To continue in a terminal, close the adapter first, then run `codeninja --restricted --resume <sessionId>` in the same project.

The transport is intended for local pipes on the CLI's Linux, macOS and Windows platforms. The subprocess example has been exercised on macOS ARM64 with the scripted client, not a live editor. Client-specific configuration and optional extensions vary. Clients must support the subset below; in particular this is **not** LSP's `Content-Length` framing or the [one-shot JSONL event stream](jsonl-output.md).

## What the operator authorizes

- Put `acp` **first**. The only session flags here are `--restricted` or `--trust-project`, `--mode ask|plan|edit`, `--profile NAME`, `--effort LEVEL` and `--harness standard|lean|custom`. Restart to change the launch policy. Don't allow an unreviewed checkout to supply the executable, arguments, working directory, user home or environment.
- No interactive trust prompt. Unknown projects use [restricted startup](security.md); `--restricted` overrides even a saved grant. Without that flag a saved grant can enable project configuration, hooks, integrations and shell tools. `--trust-project` explicitly trusts the operator's root for this run; never hard-code it for arbitrary projects. A grant created after launch can't promote the running adapter. Revocation of a saved grant blocks new attachments made under that grant; close existing sessions to stop them. Trusted startup needs Git, Bash and ripgrep ≥15. No tmux panes or Herdr reporting in ACP.
- **Local only, not a sandbox.** `isolated acp`, `acp --isolation docker`, a `minimal` harness and wire requests for an isolation backend are unsupported, not invitations to retry locally. When host access must be prevented, do not use this command. Run the separate [Docker launcher](isolation.md) from a terminal.
- New and resumed sessions use **ask** unless the operator supplied `--mode`. A stored edit mode cannot grant edits. `/edit`, `/config` and similar prompt text go to the model literally. No mode or model switch, new execution root, permission dialog, interactive plan approval, automatic goal loop or automatic handoff. The same model tool gate, hook rewrites and rechecks, `UserPromptSubmit` blocking and `Stop` continuations apply. Trusted integrations can run even in ask mode.
- `--profile` overrides the stored profile on load. Otherwise a load checks the saved main profile, not the current default. Normal profile/effort validation, trust-separated storage, usage accounting and eligible [turn checkpoints](undo.md) still apply. New/load checks configuration before starting model work. ACP cannot activate additional roots. If a CLI session still has additional directories, resume in the CLI and use `/add-dir remove <path>` before loading it here. Its **history** still requires separate grants for those directories. Treat your editor as trusted to see the transcript and submit prompts within these permissions.

## Protocol contract

Send one UTF-8 JSON-RPC `2.0` object per LF-terminated line; CRLF is fine. Use distinct signed 64-bit integer or control-free string IDs for outstanding requests. Messages may be interleaved by session; match responses by `id` and updates by `params.sessionId` and `toolCallId`. Read stdout continuously. No batches, duplicate JSON keys, delegated filesystem/terminal requests or interactive authentication. Unknown parameters and nonempty `_meta` are rejected on session creation, loading and prompting; an empty object or `null` is fine. Client capability offers and cancellation may include opaque `_meta` objects, which the adapter ignores. Maximum input frame 1 MiB, nesting depth 32. An oversized line is discarded through the next LF. A stalled output queue over 16 MiB aborts the connection rather than blocking a tool or accumulating unbounded output.

| Method | Direction and support |
| --- | --- |
| `initialize` | Client request, once. Send a positive integer `protocolVersion` (1–65535). For a mismatch the agent returns **1**; disconnect if you can't use it. Optional `clientInfo` has `name`, `version`, optional `title`. Optional `clientCapabilities` accepts boolean `terminal`, `auth.terminal` and `fs.readTextFile` / `fs.writeTextFile` flags and `session`, `subagents`, `plan` and `elicitation` objects. These offers grant no access. Agent advertises `loadSession: true`, no image, audio or embedded context, `authMethods: []`. |
| `session/new` | Client request: absolute `cwd`, `mcpServers: []`. Omit `additionalDirectories`, `configOptions` and `systemPrompt` (also accepts `[]`, `[]` and `null`, respectively). Returns `{ "sessionId": "…" }` after creating and locking the session. |
| `session/load` | Client request: same fields and full `sessionId`. Replays visible history via `session/update` before replying `{}`. Does not rerun past tools. |
| `session/prompt` | Client request: `sessionId`, `prompt` array of `{ "type": "text", "text": "…" }` or `{ "type": "resource_link", "name": "…", "uri": "…" }`. Adjacent text blocks concatenate exactly. Links become inline JSON references with just the type, name and URI. The adapter does not open or fetch them; access through a model tool still requires the usual permissions. Annotations are ignored. Blank input, images, audio and embedded resources are not supported. One final result with `stopReason` (`end_turn`, `cancelled` or `max_tokens` for context overflow) or one error. |
| `session/update` | Agent notifications: `user_message_chunk` on replay, `agent_message_chunk` for committed text, `tool_call` with title, kind and `in_progress`, then `tool_call_update` with the same ID and `completed` or `failed`. No reasoning, spinner, ANSI controls, raw exception messages or request arguments. |
| `session/cancel` | Client **notification** with `sessionId` only, no `id` or separate reply. Unknown or idle IDs have no effect. Wait for the original prompt's terminal response before sending the next one. |

Text arrives when a round commits, not token by token. Tool activity can arrive earlier. Notifications cover root calls, including a start/finish pair for calls that didn't run. A delegated run is represented by its root call, not the child's private conversation. Successful tool output previews are limited to 16,384 UTF-16 code units; failed calls use a generic explanation. The stored transcript, not the editor preview, is the source of truth. On replay the original outcome enum is unavailable; text results starting with `error:` are shown as failed. User input comes from saved prompt provenance and steering records, not injected context; older unmarked prompts are omitted from display. Reasoning may still be stored for compatible provider replay. File contents, tool results and visible model replies can contain secrets: keep editor logs private.

### Example exchange

Send these requests **one at a time**, waiting for each response and substituting the returned session ID and actual physical paths:

```jsonl
{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{}}}
{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":"/absolute/path/to/workspace","mcpServers":[]}}
{"jsonrpc":"2.0","id":3,"method":"session/prompt","params":{"sessionId":"<id>","prompt":[{"type":"text","text":"Read /absolute/path/to/workspace/README.md and summarize it."}]}}
```

The example provider requests `Read`. The client receives `tool_call`, `tool_call_update`, and then:

```jsonl
{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"<id>","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Example project"}}}}
{"jsonrpc":"2.0","id":3,"result":{"stopReason":"end_turn"}}
```

To interrupt a running prompt, send `{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"<id>"}}`. Cancellation is cooperative. Already completed writes and tool results are not rolled back; the normal turn loop preserves call/result pairs. A completion already delivered is final. Closing stdin is a disconnect, not a request to finish queued work. It cancels all in-flight starts and turns and releases connections and file locks. Don't pipe a prompt and immediately close stdin.

### Concurrency and errors

Up to 16 open or opening sessions per process, one turn per session. Different sessions can progress concurrently but share the same working tree; avoid conflicting edits. A second prompt for a busy session is rejected, never queued. There is no `session/close` method in this subset. To release a writer, close the process. The CLI and another ACP process cannot attach while it holds the lock, even before the first prompt.

`session/load` requires an intact root session with a matching file ID and physical workspace in the same trust partition. Unlike `--resume`, it won't repair an interrupted tail or accept ambiguous tool pairs. Review the file and use [terminal recovery](session-recovery.md) if needed. No history is streamed for a failed validation. For a fresh ACP connection, initialize again, send `session/load` instead of `session/new`, and wait for its response before prompting.

| Code | Action |
| --- | --- |
| `-32700`, `-32600`, `-32601`, `-32602` | Correct JSON/framing, request envelope, unsupported method or parameters respectively. Notifications get no response. |
| `-32000` | Authentication required. Supply credentials outside ACP and restart. |
| `-32010` | Check settings, main profile, prompt variant, harness and effort; restart after fixing the operator configuration. |
| `-32001`, `-32002` | Busy/already attached, or unknown session. Wait, close the other writer, or check project and trust level. |
| `-32003`, `-32004` | Initialize first, or restart after the session limit. |
| `-32005`, `-32006`, `-32007` | Check session integrity/identity, grants and resume policy, or trusted runtime prerequisites. |
| `-32008`, `-32009`, `-32603` | Prompt blocked by hook, failed turn, or internal/storage error. Check operator policy and provider configuration. Don't blindly retry a tool-bearing turn. |

## Offline smoke test

From the trusted source checkout on macOS or Linux with the CLI prerequisites and Python 3:

```sh
dotnet test tests/CodeNinja.Tests -warnaserror --filter FullyQualifiedName~AcpTests
CODENINJA_CMD="$PWD/src/CodeNinja/bin/Debug/net11.0/CodeNinja" \
  python3 -B -m unittest discover -s tests/e2e/harness -p test_acp.py -v
```

[The scripted client](../tests/e2e/harness/test_acp.py) creates a temporary home and workspace, supplies the `fake` profile pointing only to a loopback SSE provider, and drives the command above. It checks the example, lock conflicts, cross-process load and CLI resume, malformed and damaged input, HTTP and real shell cancellation, follow-up turns and disconnect cleanup. The standard harness also runs it against the installed package. No live credentials or editor installation are required.
