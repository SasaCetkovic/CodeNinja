# CodeNinja architecture

A single prompt can take several trips to the model. Suppose you run:

```bash
codeninja --mode edit -p "Fix the broken link in README.md"
```

Here's one way that **turn** could play out. Each assistant reply, together with the results of any tools it called, makes up one **round**.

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

A **session** holds the conversation across turns. If the connection drops halfway through the final answer, the session already contains the edit and its result. Resuming restores that history without running the edit again.

## Starting a session

CodeNinja is a .NET 11 command-line application. `Program` sets up dependency injection and hands off to `CommandLineBuilder`. Commands such as `profiles` have their own handlers and never start an agent.

For a session, the CLI finds the Git root, falling back to the working directory outside a repository. With `--worktree`, it enters the selected worktree before loading project settings. The root determines which instructions the model sees, where commands run by default and which sessions appear under `/resume`.

[`SettingsLoader`](../src/CodeNinja/Config/SettingsLoader.cs) applies user settings over the shipped defaults, followed by project settings, project-local overrides and command-line options. The selected [profile](model-profiles.md) names a model and its provider. To build a working client, `ProfileResolver` looks up the provider's protocol, endpoint and authentication settings, then expands environment variables. A project can override the endpoint that receives your credentials.

[`SessionCommand`](../src/CodeNinja/Cli/SessionCommand.cs) uses the same [`Repl`](../src/CodeNinja/Cli/Repl/Repl.cs) for a one-shot prompt and an interactive conversation. `Repl` owns the MCP and language server connections. Replacing the current `Session` during `/resume`, `/clear` or a handoff leaves those connections open.

[ACP](acp.md) is another front end to the same `SessionCommand`, `ReplFactory` and root turn pipeline. `AcpServer` reserves one active prompt per attached session and owns its `Repl` until disconnect. `AcpTerminal` maps committed response text and typed tool events directly to `session/update` notifications. It never parses rendered output. A single writer frames responses and notifications, independent of the input reader so cancellation can interrupt a pending request.

## What the model receives

[`PromptAssembler`](../src/CodeNinja/Session/PromptAssembler.cs) builds a system message separately from the transcript. It starts with the profile's prompt variant and the absolute project root. To find the variant, `PromptLibrary` looks in the project first, then in the user's prompt directory, then in the defaults embedded in the executable.

For project instructions, CodeNinja reads `AGENTS.md` at the root, falling back to `CLAUDE.md` there only if `AGENTS.md` is absent. It also reads `~/.claude/CLAUDE.md` if present. The system message includes a catalog of skills, but the model gets a skill's full instructions only on activation.

The repository map at the end of the system message is a snapshot. Rebuilding it after every edit would change the start of the request and prevent the provider from reusing that part of its prompt cache. For the same reason, switching modes leaves the system message and the sorted tool definitions alone. The mode change goes into the next user message, so the transcript shows when it took effect.

## Running a turn

In both one-shot and interactive runs, `UserPromptSubmit` hooks can block a prompt before [`TurnLoop`](../src/CodeNinja/Session/TurnLoop.cs) records it. Once accepted, the prompt becomes part of the transcript. `TurnLoop` prepends the system message to that history and calls the `IChatClient` pipeline built by `Repl.CreateClient`:

```mermaid
flowchart TD
    TurnLoop --> F[FunctionInvokingChatClient]
    F -->|model requests| RepairChatClient
    F -->|tool calls| ToolInvoker
    RepairChatClient --> ProviderDiagnosticsChatClient
    ProviderDiagnosticsChatClient --> P[Protocol client]
```

`FunctionInvokingChatClient`, part of `Microsoft.Extensions.AI`, passes calls to `ToolInvoker` and sends the results back in the next request. While that loop runs, `TurnLoop` streams output to the terminal and saves each completed round.

The protocol client translates `ChatMessage` objects and tool definitions to Chat Completions, Responses or Anthropic Messages. It retries transient connection and HTTP failures before the reply starts streaming. A broken connection partway through a reply fails the turn rather than replaying text the user has already seen.

A complete reply can still name an unknown tool or contain malformed JSON. [`RepairChatClient`](../src/CodeNinja/Providers/RepairChatClient.cs) lets text stream through but holds back the calls until it has checked the whole reply. It retries with the same history up to `tools.maxRepairs` times. Once retries run out, malformed calls get error results while valid calls can still run.

The same check catches normal stops with neither visible text nor a tool call. It retries the pending request at most twice, within `tools.maxRepairs` (`0` disables repairs). Exhaustion fails the turn instead of committing an empty assistant message. A refusal, filter, length limit or interrupted stream never qualifies for empty-reply repair. See [attempt accounting and exit status](jsonl-output.md#empty-replies).

Because `ProviderDiagnosticsChatClient` wraps the protocol client directly, each repair attempt gets its own diagnostic record. Text from a discarded attempt may still be visible on screen, but none of its tools run and the reply never enters the transcript.

[`ContextOverflow`](../src/CodeNinja/Providers/ContextOverflow.cs) recognizes oversized requests in HTTP and stream errors, excluding transient rate limits. In a trusted interactive session the operator can answer `y` to write a handoff without model notes and start fresh. The next prompt carries the handoff; answering `n` or pressing Enter keeps the original session. A line containing a different command or prompt stays in the original session as the next input. Switching sessions clears unsent drafts. A one-shot run uses its existing [handoff limit](jsonl-output.md#handoff). Neither path retries the original turn. Restricted sessions never hand off.

After a successful turn, `Repl` runs `Stop` hooks and checks any active goal. Either a blocking `Stop` hook or an unmet goal can start another turn. In interactive sessions, `Repl` can then offer to implement a written plan.

## Which calls can run

The model can see `Edit` even in ask mode. [`ModeGate`](../src/CodeNinja/Tools/ModeGate.cs) checks the call itself, including its arguments and any restrictions on the agent. In plan mode the `Read` above would succeed, but the edit to `README.md` would be blocked because plan writes are limited to `.agents/plans/`.

When a reply requests several tools at once, `WriteSequencer` runs writes and commands in call order. Reads can overlap them, so a `Read` in the same batch as an `Edit` might see the old file.

[`ToolInvoker`](../src/CodeNinja/Tools/ToolInvoker.cs) checks for repeated calls, validates the arguments against the tool's schema and applies the gate before running `PreToolUse` hooks. If a hook replaces the arguments, the invoker checks the schema and gate again. A `PostToolUse` hook can affect the result returned to the model, but it can't undo a file write.

Modes don't sandbox the process. `Read` accepts paths outside the project. Ask and plan check shell command prefixes and syntax, but in edit mode the shell can write beyond the file tools' scope. Project hooks run as external commands outside the mode gate.

### Search, language servers and MCP

`Grep` and `Glob` use ripgrep. [`Search`](../src/CodeNinja/Search/SearchEngine.cs) combines ripgrep matches with definitions from the same [Tree-sitter](tree-sitter-grammars.md) index that powers `Symbols`, merging hits on the same line before ranking them. By default, all three ripgrep searches include ignored files, while symbol discovery always respects ignore rules.

For navigation that depends on what a name refers to, the [LSP tool](lsp.md) asks a language server. `LspManager` starts the appropriate server on demand and reuses it across calls.

[MCP servers](mcp.md) add their own tools to the model's catalog. CodeNinja discovers them at startup and wraps each as an `AIFunction` for the same invoker that runs built-ins. An interactive prompt can appear while discovery is still running, but the first turn waits for it to finish.

By default, only MCP tools with `readOnlyHint: true` qualify as reads. A server setting can override that classification. Even an explicit `write` setting requires edit mode because the adapter doesn't tell `ModeGate` which arguments represent file paths.

## Saving and restoring a conversation

Only [`Session`](../src/CodeNinja/Session/Session.cs) appends to the transcript. It saves one user message or one complete assistant round at a time, writing through [`SessionStore`](../src/CodeNinja/Session/SessionStore.cs) before making the new in-memory snapshot available to readers. If tools finish out of order, `TurnLoop` matches results by call ID and stores them in the order the model requested them.

On cancellation or failure, `TurnLoop` drops an unfinished reply if it has no tool results. If a result has already arrived, it tries to save the round with `error: not executed` for any missing results. A file write and a transcript append are separate operations: a crash between them can leave a change on disk with no record in the conversation.

Each project has its own directory under `$XDG_STATE_HOME/codeninja/sessions/` or `~/.local/state/codeninja/sessions/`. `SessionStore` locks `<id>.jsonl` while it's in use. On reopening, it truncates a partial last line or an incomplete final round. Corruption earlier in the file stops the resume.

The adjacent `<id>.log.jsonl` holds diagnostics. The [JSONL output for scripts](jsonl-output.md) is a separate stream of events on stdout. Neither is used to resume a session.

The root session and its children share a [`UsageLedger`](../src/CodeNinja/Session/UsageLedger.cs). The per-request diagnostics observer passes it counters even for failed or discarded attempts. It saves only accounting fields in `<id>.usage`, independently of the transcript and log. [`/usage`](model-profiles.md#session-usage-and-api-pricing) reads the combined snapshot; `session.Usage.ForAgent(session.SessionId)` isolates an agent's own counts. Resume loads the sidecar once. Clear and handoff start a new ledger, even when chat or goals carry over.

| Operation | Conversation history | Goal, additional directories and chat |
| --- | --- | --- |
| Resume | Reopen the saved session and rebuild the system message. | Restore from the saved session and its chat file. |
| Clear | Start an empty session. The old file remains available. | Drop them. |
| Handoff | Start a new session with the handoff file's contents in the next prompt instead of copying the transcript. | Carry them over. |

Unless you pass `--mode`, an interactive resume restores the last recorded mode and a one-shot resume uses `ask`.

When replaying history for a different model or protocol, `ReasoningStripper` removes reasoning text from the in-memory copy. Signed or encrypted reasoning data also requires the same provider. The original messages stay on disk.

## Delegating work

The CLI registers [`Agent`](../src/CodeNinja/Cli/Repl/ReplSubagents.cs) as a tool. An in-process child runs its own `Session` and `TurnLoop`, either starting fresh or forking the parent's committed history. The round that called `Agent` is waiting for its result, so the fork excludes that entire round.

An explicit choice of child profile takes precedence over the agent type's default. If neither specifies a profile, `Agents` can ask `IDecisionRunner` for a recommendation. Without one, the child inherits the parent's profile if permitted.

A child can't widen the parent's mode or delegate again. Parent and child share a working tree but have independent `WriteSequencer` instances, so their edits can overlap.

An external runner launches another CLI with its own tools and credentials. CodeNinja rejects requests to fork the conversation or impose a restricted edit scope on a runner whose file writes it can't check.

The main agent and in-process children share a chat in `.codeninja/chats/<sessionId>.jsonl` under the project root, with a read position per agent. Interactive Claude panes can also join the chat.

When a child calls [`RequestInput`](../src/CodeNinja/Cli/Repl/ReplQuestions.cs), `Repl` asks the main model a question using a snapshot of the main conversation. The request keeps the same tool definitions but disables execution and adds nothing to the main transcript. If the model needs a human decision, CodeNinja can open a tmux question pane or use a suggested default. The child gets the answer directly as a tool result. Other agents can read the question and its resolution in chat.

## Component boundaries

The top-level namespaces under `src/CodeNinja` share one assembly. [`NamespaceDependencyTests`](../tests/CodeNinja.Tests/Architecture/NamespaceDependencyTests.cs) checks compiled signatures and method bodies against a list of allowed references. Here are the rules for the turn loop and agent routing. Each arrow means "may reference directly".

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

`Agents` can use `Session`, and `Session` can use `Providers`, but `Agents` can't call a provider directly. In the other direction, `Session` has no dependency on `Agents` or `Cli`. The CLI supplies the `Agent` function and implements `ITurnTerminal`, so the same turn loop works for a child, an interactive terminal or a script.

The CLI connects the interfaces in `Decisions` to [Jev](jev.md), an optional service. `Agents`, `Search`, `Hooks` and `Skills` depend on those interfaces rather than the service client. Each caller has a local fallback. For instance, if ranking is disabled or the service times out, `Search` keeps the original result order.
