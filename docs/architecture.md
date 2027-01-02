# CodeNinja architecture

A single prompt can take several trips to the model. If you ask CodeNinja in edit mode to fix a broken link in `README.md`, the full exchange is a *turn*, and each assistant reply together with its tool results is a *round*:

```mermaid
sequenceDiagram
    participant C as CodeNinja
    participant M as Model
    C->>M: Prompt and project context
    M-->>C: Read README.md
    Note over C: Read the file and save round 1
    C->>M: History with file contents
    M-->>C: Edit the link
    Note over C: Apply the edit and save round 2
    C->>M: History with edit result
    M-->>C: Final answer
    Note over C: Save round 3
```

A *session* spans turns. Because each round is saved as it finishes, dropping the connection during the final answer doesn't lose the edit; resuming restores that history without running it again.

## Starting a session

CodeNinja is a .NET 11 CLI. Commands like `profiles` run on their own and never start an agent.

For a session, the CLI finds the Git root (or the working directory outside a repo), entering `--worktree` first so project settings come from the worktree. That root determines which instructions the model sees, where commands run by default, and which sessions `/resume` lists.

[`SettingsLoader`](../src/CodeNinja/Config/SettingsLoader.cs) layers user settings, project settings, project-local overrides, and CLI flags over the defaults. The selected [profile](model-profiles.md) picks a model and provider, whose protocol, endpoint, and auth settings are resolved with environment variable expansion. Keep in mind that a project can override the endpoint that receives your credentials.

[`SessionCommand`](../src/CodeNinja/Cli/SessionCommand.cs) uses the same [`Repl`](../src/CodeNinja/Cli/Repl/Repl.cs) for one-shot prompts and interactive sessions. `Repl` owns the MCP and language server connections, so replacing `Session` during `/resume`, `/clear`, or a handoff leaves them open.

[ACP](acp.md) is another front end to the same `SessionCommand` and turn pipeline, owning a `Repl` per attached session until disconnect with one active prompt at a time. It converts committed response text and typed tool events directly into protocol notifications rather than parsing rendered output, and uses a single writer independent of the input reader so cancellation can interrupt a pending request.

## What the model receives

[`PromptAssembler`](../src/CodeNinja/Session/PromptAssembler.cs) builds the system message separately from the transcript. It loads the profile's prompt variant (checking the project, the user's prompt directory, then embedded defaults), adds the project root, and reads instructions from `AGENTS.md` at the root (falling back to `CLAUDE.md` only when `AGENTS.md` is absent) plus `~/.claude/CLAUDE.md` if present. Skills are listed only as a catalog; full instructions load when a skill is activated.

The repository map at the end of the system message is a snapshot, and switching modes leaves the system message and sorted tool definitions untouched. Both keep the request prefix stable so providers can reuse their prompt cache. Mode changes go into the next user message instead, which also records in the transcript when the new mode took effect.

For a one-shot `--system-prompt` run, the effective prefix contains only the supplied literal. Assembly, prefix hashes and context accounting use the same projection. Automatic handoff and native context forks retain the override. Fresh native children use their own variant and the normal trust-filtered project context. The override isn't saved for later resume and isn't passed to external runners. [Conflicting wire fields](model-profiles.md#customizing-profiles) are rejected rather than silently overriding it.

## Running a turn

In both one-shot and interactive runs, `UserPromptSubmit` hooks can block a prompt before [`TurnLoop`](../src/CodeNinja/Session/TurnLoop.cs) records it. Accepted prompts enter the transcript; `TurnLoop` prepends the system message and calls the `IChatClient` pipeline while streaming output and saving each completed round:

```mermaid
flowchart TD
    TurnLoop --> F[FunctionInvokingChatClient]
    F -->|model requests| RepairChatClient
    F -->|tool calls| ToolInvoker
    RepairChatClient --> ProviderDiagnosticsChatClient
    ProviderDiagnosticsChatClient --> P[Protocol client]
```

`FunctionInvokingChatClient` (from `Microsoft.Extensions.AI`) sends tool calls to `ToolInvoker` and returns results on the next request. The protocol client translates requests to Chat Completions, Responses, or Anthropic Messages. Transient connection and HTTP failures and certain first-event server errors can retry the same bytes with backoff. A drop mid-stream fails the turn rather than replaying text the user already saw.

In an interactive operator turn, a [steer during parallel delegation](interactive-input.md#when-main-is-waiting-for-parallel-agents) can return control to main without ending any child. [`ReplAgentWait`](../src/CodeNinja/Cli/Repl/ReplAgentWait.cs) pairs each unfinished call with a receipt and keeps its actual task alive. This preserves one result per call in the next provider request. Until the remaining answers are collected, main can reply or use its existing chat tools; children keep their own permissions. The final answers arrive as untrusted data in a single continuation, not a second result for an old call ID. The turn owns cancellation and cleanup, including while waiting for that continuation.

[`RequestRecovery`](../src/CodeNinja/Providers/RequestRecovery.cs) checks validation errors against the outgoing payload. Before any output, it can identify a rejected optional parameter to omit or a Responses policy error that calls for limiting the work to permissible parts. [`RepairChatClient`](../src/CodeNinja/Providers/RepairChatClient.cs) applies those adjustments only to the pending request. It also handles empty replies and gives the model specific guidance when it sends a malformed tool call. All these [repairs](jsonl-output.md#request-recovery) share `tools.maxRepairs`.

Text streams through, but tool calls wait until the reply finishes. Once retries run out, malformed calls get error results while valid ones can still run, whereas an empty reply fails the turn instead of committing an empty message. Because `ProviderDiagnosticsChatClient` wraps the protocol client directly, each repair gets its own diagnostic record. Discarded attempts may leave text on screen, but none of their tools run and nothing enters the transcript.

In a trusted interactive session, `/handoff` extracts local facts and requests model notes with tools disabled before asking whether to switch. `/handoff skip-notes` skips the request altogether and includes the latest instructions with the local facts. Both commands write the file before confirmation; only accepting the switch queues its contents for the next prompt. This manual choice doesn't change automatic overflow handling.

[`ContextOverflow`](../src/CodeNinja/Providers/ContextOverflow.cs) identifies oversized requests in HTTP and stream errors, excluding transient rate limits. When that happens, a trusted interactive session can offer a fresh handoff without model notes, and a one-shot run uses its [handoff limit](jsonl-output.md#handoff). Neither path retries the original turn, and restricted sessions never hand off.

After a successful turn, `Repl` runs `Stop` hooks and checks any active goal; either a blocking hook or an unmet goal can start another turn. Interactive sessions can also offer to implement a written plan.

## Which calls can run

Because tool definitions stay fixed across mode switches, the model still sees `Edit` in ask and plan mode. [`ModeGate`](../src/CodeNinja/Tools/ModeGate.cs) checks each call against its arguments and any agent restrictions. In plan mode, reading `README.md` succeeds, while editing it is blocked because plan writes are limited to `.agents/plans/`.

[`ToolInvoker`](../src/CodeNinja/Tools/ToolInvoker.cs) checks for repeated calls, validates arguments against the tool schema, applies `ModeGate`, and then runs `PreToolUse` hooks. If a hook replaces the arguments, schema validation and `ModeGate` run again. `PostToolUse` hooks can alter the result returned to the model, but they can't undo a file write. When a reply batches multiple tool calls, `WriteSequencer` serializes writes and commands in call order while reads can overlap them, so a `Read` batched with an `Edit` may see the old file.

Modes don't sandbox the process. `Read` accepts paths outside the project, and project hooks run as external commands outside `ModeGate`. Ask and plan check shell command prefixes and syntax, but in edit mode the shell can write beyond the file tools' scope.

### Native file coordination

[`MutationRoom`](../src/CodeNinja/Cli/MutationRoom.cs) reserves a target after validation and pre-hooks, before the invoker reads its before-image. The reservation spans the actual built-in `Edit`, `Write` or `Delete`, even if the caller times out first. Different targets can proceed concurrently. Invokers in the same process and checkout share reservations and known revisions, not room identities or claims. Where available, file and canonical path identities detect aliases; unresolved aliases fall back to path checks without attribution.

`Write` and `Delete` reject a known changed revision until the invoker completes a fresh full `Read` in a separate round. Confirmed absence can establish the baseline for recreation. A partial, truncated or blocked read doesn't clear a conflict. `Edit` instead requires a unique `old_string`, counting even overlapping matches (`aa` in `aaa`). With `replace_all: true`, it replaces and counts non-overlapping matches from left to right.

A reservation is not held between calls. Advisory claims can produce a warning, not a denial. Shells, hooks, MCP, external CLIs and other processes bypass these checks; this isn't a filesystem lock or a permissions boundary.

[Verify](verification.md) applies the normal tool policy to each caller. Its room-local queue serializes a build and its dependent tests without locking source edits. Live .NET groups also lease the checkout's output lane across participating processes. Snapshot groups instead use one private mirror per room. A content manifest identifies the copied inputs; a separate checkout check reports freshness. Late callers must match the running build's inputs. Snapshot .NET solutions and command recipes reuse the last successful build when the source, toolchain and artifact fingerprints match. Recipes can opt out. For automatic discovery, the scanner freezes the copied file and directory names. New entries created by a build count as outputs, never as new inputs, and a build without a nonempty output isn't retained. Test results are never reused. A native write receipt is at most an attribution hint for a matching file, not evidence of what caused an error.

### Search, language servers and MCP

`Grep` and `Glob` wrap ripgrep, and [`Search`](../src/CodeNinja/Search/SearchEngine.cs) combines ripgrep matches with definitions from the [Tree-sitter](tree-sitter-grammars.md) index used by `Symbols`. Ripgrep searches include ignored files by default, whereas symbol discovery always respects ignore rules. With `respectIgnore: true`, `Grep` applies ignore rules even to an explicit file or directory without a `glob` or `type` filter.

Scoped discovery anchors exclusions at the directory containing the applicable ignore files, resolves listed paths relative to that same directory, and prunes siblings. Because a positive ripgrep glob overrides `--type`, Grep intersects the two file lists when both filters are set. `Search` and `Symbols` index files in bounded parallel batches, then combine definitions in input order. `Search` keeps text hits and other files' definitions if one file fails to parse. When a search passes an explicit list of files to ripgrep, CodeNinja batches the arguments in listing order. On Windows the quoted command, including the executable and terminating NUL, must fit in 32,767 UTF-16 code units. Grep applies the output cap across batches, counting context separators and keeping only complete records when truncated. With context enabled, a new batch starting with a text group needs a `--` separator after earlier hits. A binary-file notice doesn't, so Grep checks the first record before charging the separator.

When navigation depends on what a name refers to, the [LSP tool](lsp.md) queries a language server, started on demand and reused across calls.

[MCP servers](mcp.md) are discovered at startup and wrapped as `AIFunction`s so they go through the same invoker as built-ins. Interactive prompts can appear while discovery is still running, though the first turn waits for it to finish. By default, only MCP tools with `readOnlyHint: true` count as reads unless a server setting overrides it. Even an explicit `write` setting requires edit mode because the adapter doesn't tell `ModeGate` which arguments are file paths.

## Saving and restoring a conversation

Only [`Session`](../src/CodeNinja/Session/Session.cs) appends to the transcript, one user message or completed round at a time, writing through [`SessionStore`](../src/CodeNinja/Session/SessionStore.cs) before exposing the new in-memory snapshot. Out-of-order tool results are still stored in the order the model requested them. `AppendUnit` normalizes all messages before creating a new file. If writing the initial header fails, the store closes and tries to remove only the file it just created, so the same session ID can be retried.

On cancellation or failure, `TurnLoop` drops an unfinished reply if no tool results have arrived; otherwise it tries to save the round with `error: not executed` for the missing results. Because file writes and transcript appends are separate operations, a crash between them can leave an edit on disk with no record in the conversation.

Each project has its own directory under `$XDG_STATE_HOME/codeninja/sessions/` or `~/.local/state/codeninja/sessions/`, and `SessionStore` locks `<id>.jsonl` while open. Reopening truncates a partial last line or incomplete final round, while earlier corruption blocks resume. Diagnostics go to `<id>.log.jsonl`, and [JSONL output for scripts](jsonl-output.md) streams to stdout; neither is used to resume a session.

The root session and its children share a [`UsageLedger`](../src/CodeNinja/Session/UsageLedger.cs), saved separately in `<id>.usage` and fed by per-request diagnostics so failed and discarded attempts are counted too. [`/usage`](model-profiles.md#session-usage-and-api-pricing) reads the combined totals, and per-agent counts can be isolated. Clear and handoff start a fresh ledger even when chat or goals carry over.

| Operation | Conversation history | Goal, additional directories and chat |
| --- | --- | --- |
| Resume | Reopen the saved session and rebuild the system message. | Restore from the saved session and its chat file. |
| [Resume after a move](session-recovery.md#resume-after-moving-a-project) | Under a read-only source lock, validate and publish a fresh ask-mode conversation in the new project's store. | Drop them, retaining the trust requirements of past directory instructions. |
| Clear | Start an empty session. The old file stays available. | Drop them. |
| Handoff | Start a new session with the handoff file in the next prompt instead of copying the transcript. | Carry them over. |

Unless you pass `--mode`, an interactive resume restores the last recorded mode and a one-shot resume uses `ask`. When replaying history on a different model or protocol, reasoning text is stripped from the in-memory copy (signed or encrypted reasoning also requires the same provider), leaving the original messages on disk untouched.

## Delegating work

The CLI exposes [`Agent`](../src/CodeNinja/Cli/Repl/ReplSubagents.cs) as a tool. An in-process child runs its own `Session` and `TurnLoop`, either starting fresh or forking the parent's committed history (excluding the round that called `Agent`, which is still waiting for its result). Profile selection tries an explicit choice, the agent type's default, an `IDecisionRunner` recommendation, and finally the parent's profile if permitted.

A child can't widen the parent's mode or delegate again. Parent and child share a working tree. Each has a separate `WriteSequencer`, with [native file coordination](#native-file-coordination) across invokers. External runners launch another CLI with its own tools and credentials, so CodeNinja rejects conversation forks and restricted edit scopes whose file writes it can't check.

The main agent and in-process children share a chat at `.codeninja/chats/<sessionId>.jsonl` under the project root, and interactive Claude and Agy panes can join it. When a child calls [`RequestInput`](../src/CodeNinja/Cli/Repl/ReplQuestions.cs), `Repl` asks the main model using a snapshot of the main conversation, keeping tool definitions intact with execution disabled and adding nothing to the main transcript. If a human decision is needed, CodeNinja can open a tmux or [Herdr 1](herdr.md) question pane, ask in a connected [Herdr App panel](herdr-app.md), or use a suggested default. The child gets the answer as a tool result, and other agents can read the question and its resolution in chat.

### Session chat records

[`SessionChat`](../src/CodeNinja/Session/SessionChat.cs) writes `codeninja.chat` JSONL, separate from the CLI event stream. New files have version 3. Appending to older files leaves their headers unchanged. Only `msg` and `question` allocate message IDs. The main `cursor` records delivery progress, not completion of work. Its `held` IDs identify questions passed over while still open. Reading a later resolution removes its ID, so a cursor record can acknowledge a delivery without increasing the numeric cursor. For older records without `held`, replay reconstructs the questions open when the cursor advanced.

Mentions don't interrupt a running child. When it finishes, the newest pending mention can wake it if still unread. Once the child has read the mention, unrelated unread posts don't spend a wake. An operator mention can still trigger a wake if the child hasn't posted since.

The terminal shows a `ChatPost` call before the chat accepts it. A successful message gets a `posted message #…` receipt matching the ID in the tmux or Herdr chat pane. A main `integration` report needs nonblank `text` and appears there once, like any other message. File actions marked `[no message]` only change advisory claims. Rejected calls show an error in the terminal and add nothing to the chat.

`chat.maxMessages` is `0` (unlimited) by default. A positive cap rejects new posts and questions when full; it never evicts older entries. History is still held in memory and saved on disk. A read snapshots the page and open-request IDs under the same lock as any cursor change, then formats the result outside the lock. A failed cursor write leaves the in-memory cursor advanced. The chat notifies listeners after releasing the lock, so logging the failure cannot block other agents from posting. The open-request index is rebuilt from the messages on resume and handoff.

- A side reply to children is a `msg` with `agentReply:true`. `replyToIds` identifies the messages sent to the fork, and `mentions` lists their distinct senders. These are batch targets, not a claim that every question was answered. They don't schedule extra wakes. The running parent sees the reply too. Regular text containing `@` doesn't set tool mentions.
- `request:true` opens a nonblocking dependency on main. A later `msg` with `resolves:<id>` from main or the asker closes it. This is separate from the blocking `question`/`resolution` protocol. Main gets open IDs on chat delivery and at turn start. `ChatRead` with `requests_only:true` pages the unresolved messages without advancing the cursor. Neither a side reply nor a wake budget reset clears the list.
- `lifecycle` records `spawn` (including `spawnCallId`, context and any explicit `review_of` or `replaces`), `resumed` (with `wokenBy`) and `completed` (outcome `completed`, `failed` or `canceled`). A wake retains `agent` and `childId`; a new call gets a new identity, even with forked history. This includes external runs that never join the roster. A handoff carries messages and `inheritedAgents` in the new chat, not prior run events or live children.
- `integration` links a main post by `id` and records its verification `result` and `summary` in the same append. It is an explicit report, not a check run by the harness. A handoff carries the companion record with its message under the new session ID. Review indexes these reports separately from public `verify` messages; the legacy latest field uses the larger of the two latest message IDs. Lifecycle and integration records don't consume message capacity or trigger delivery.

[File claims](../src/CodeNinja/Cli/ChatClaims.cs) compare and update one normalized project-relative path at a time in the live room, without filesystem access or symlink resolution. Ownership and the most recent 64 claim, transfer and release actions live only in that room. They survive idle periods but not resume, clear, branching or handoff. A repeated claim by the current owner doesn't add another action. They don't change mode gates or write scopes. The first message or request page previews at most 10 claims and 1,024 path characters. For a path-sorted claims-only page, pass `claims_offset` (zero-based) and optionally `limit` (default 50, maximum 200). This ignores `after_id`, never advances a cursor and can't be combined with `requests_only`.

[Interactive runners](../src/CodeNinja/Cli/Repl/ReplInteractiveRunners.cs) share the same [terminal lifecycle](../src/CodeNinja/Cli/IInteractivePanes.cs) on tmux, [Herdr 1](herdr.md#interactive-claude-and-agy) and [Herdr Core](herdr-app.md#interactive-claude-and-agy), and use an owner-only Unix socket relay. Print runs do not join chat. A successful exit without a nonblank final answer counts as a failed print run; CodeNinja keeps any reported session ID. Claude Code receives hooks via `--settings`. Agy loads a private `.agents/hooks.json` via `--add-dir`; its first `PreInvocation` identifies the root conversation and waits for chat registration. On `Stop`, CodeNinja reads the completed response from the reported transcript for the parent, not the room. Agy's nested conversations cannot answer on behalf of the child. Only an operator-triggered wake can fall back to posting the final answer when the child hasn't posted since the mention. A mention wake checks permissions before using the existing pane or reopening it with `--conversation` for Agy or `--resume` for Claude.

Interactive Claude and Agy children use `codeninja-chat claim <path>`, `release <path>`, `transfer <path> <agent>`, `post --request`, `post --resolves <id>` (or `--resolves=<id>`), `read --requests-only` and `read --claims-offset <n>` through the same room.

### Session chat issues

```text
ChatPost {"issue_action":"open","text":"Parser drops a trailing empty field; it misreads CSV rows ending in a comma."}
ChatPost {"issue_action":"assign","issue_id":12,"assignee":"agent-2","mentions":["agent-2"],"text":"Fix the parser and add a regression test."}
ChatPost {"issue_action":"ready","issue_id":12,"text":"Fixed; the trailing-field regression test passed."}
ChatPost {"issue_action":"close","issue_id":12,"text":"Confirmed on the current checkout."}
```

Use the opening post's stored ID for `issue_id`. Main assigns to itself or a live member, reassigns, unassigns back to `open`, or closes with a disposition. A child can take an unassigned issue with `assignee:"self"` and only its current assignee can mark it ready. Closed issues stay closed. Every transition needs nonblank `text`, must be separate from requests, integration and file actions, and only wakes anyone through explicit `mentions`. Assignment grants neither write access nor a claim. A full chat can refuse an update; wait for its receipt before delegating dependent work.

`ChatRead {"issues":"open"}` includes assigned and ready issues; `"all"` includes closed ones. Page by opening ID with `after_id` and `limit` (default 50, maximum 200), or look up one with `ChatRead {"issue_id":12}` alone. These reads don't acknowledge messages. The interactive relay also accepts `read --issues open`, `read --issue-id 12` and `post --issue <action>` with `--issue-id` and `--assignee` where applicable; it doesn't let a child act as main.

[`ReplReviewWorkflow`](../src/CodeNinja/Cli/Repl/ReplReviewWorkflow.cs) supplies reporting instructions once per eligible transcript and at native child startup, matching the chat tools each agent can use. The marker is checked only in committed harness context, not in text the user typed. A `--system-prompt` override suppresses new guidance on main and inherited forks without rewriting old turns. Interactive Claude and Agy get the relay equivalent. Print runners return findings to main. CodeNinja doesn't infer issues or integration results from prose.

Issue transitions are optional `issue` metadata on a committed `msg`, not a separate record or a second message. Resume and handoff replay those transitions, not the workers: past assignees can be unavailable until main reassigns. Clear and fresh branches don't inherit issue state. Older binaries may drop issue metadata when copying chat history. Main sees unresolved issues independently of the unread cursor; neither a test result nor an integration report closes them.

## Component boundaries

The top-level namespaces under `src/CodeNinja` share one assembly. [`NamespaceDependencyTests`](../tests/CodeNinja.Tests/Architecture/NamespaceDependencyTests.cs) checks compiled signatures and method bodies against the allowed references. For the turn loop and agent routing, each arrow means "may reference directly":

```mermaid
flowchart LR
    Cli --> Agents
    Cli --> Session
    Agents --> Session
    Session --> Providers
    Agents --> Decisions
    Cli --> Decisions
    Cli --> Jev
    Jev --> Decisions
```

`Agents` goes through `Session` rather than calling `Providers` directly, and `Session` doesn't depend on `Agents` or `Cli`. Because `Cli` supplies the `Agent` tool and implements `ITurnTerminal`, the same turn loop serves interactive terminals, scripts, and child agents.

`Cli` connects the interfaces in `Decisions` to [Jev](jev.md), an optional service. `Agents`, `Search`, `Hooks`, and `Skills` depend only on those interfaces, each with a local fallback (for example, `Search` keeps the original result order if ranking is disabled or Jev times out).
