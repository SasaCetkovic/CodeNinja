# CodeNinja

CodeNinja is a coding agent for the terminal. Ask a question about a repository, review a plan, or let the agent edit files and run commands. You can work interactively or send a single prompt from a script.

[Installation](#installation) · [First run](#usage) · [Sessions](#sessions) · [Settings](#settings) · [Models](#model-profiles) · [Sub-agents](#delegating-to-a-sub-agent) · [Tests](#running-the-tests)

## Prerequisites

On Linux, macOS, Windows or WSL, install:

- The .NET 11 SDK to build and install CodeNinja. The packaged tool needs the .NET 11 runtime.
- Git, Bash and ripgrep (`rg`) 15 or newer on `PATH`. Use absolute `PATH` entries.
- PowerShell 7.6+ (`pwsh`) if you use the PowerShell tool, the default on Windows.

On native Windows, install Git for Windows. Hooks need Bash even when the agent uses PowerShell, and CodeNinja won't use WSL's `bash.exe`. Editor commands that rely on `/bin/sh` (Ctrl+G, prompt editing and handoff review) don't work on native Windows. ChatGPT login falls back to a device code.

## Installation

Download `codeninja.1.0.0.zip` from [GitHub Releases](https://github.com/SasaCetkovic/CodeNinja/releases) and extract the packages into `./nupkg`. To build them from source instead, run `dotnet pack src/CodeNinja -c Release -o ./nupkg` from the root of a clone.

Install the global .NET tool from that folder:

```bash
dotnet tool install -g codeninja --source ./nupkg
codeninja --version
```

Use `--source`, not `--add-source`, to install only from the local folder. To reinstall the same version, run `dotnet tool uninstall -g codeninja` first. Only releases explicitly published to NuGet.org also support `dotnet tool install -g codeninja --version 1.0.0` without a local source.

### Native AOT build

[Build a standalone binary](docs/native-aot.md) that runs without a separate .NET runtime.

## Usage

An unfamiliar checkout starts **restricted**. On a terminal, press Enter to stay restricted, `once` to trust this run or `trust` to remember the decision. For automation, use `--trust-project` only for a reviewed checkout or `--restricted` to override a saved grant. Use `codeninja trust [status|grant|revoke] [directory]` to inspect or change saved trust.

Restricted sessions ignore project settings and instructions. They expose only local file tools, not shell, Git snapshots, hooks, MCP, language servers, handoffs or agents. Trusted projects can redirect credentials to a provider or run programs even in ask mode. The examples below that rely on these features assume a trusted project. [Trust, migration and limitations](docs/security.md).

Trust, edit permissions and isolation are separate. To keep execution off the host, build the [Docker worker](docs/isolation.md), then run `codeninja isolated --proxy-port 8080 --model local-coder` with an approved local model gateway and a dedicated, secret-free workspace. The worker starts restricted in ask mode with disposable state. Project edits persist in writable modes. Setup failure never falls back to local execution.

Run `codeninja profiles` to see which credentials each model needs. Set the API key for the provider you want to use, or [sign in with ChatGPT](#sign-in-with-chatgpt). For example, with `ANTHROPIC_API_KEY` set:

```bash
codeninja --profile "Claude Sonnet 5.5"
```

You can also run `codeninja` on its own. Unless you've set a default, it picks the first [main profile](docs/model-profiles.md#shipped-profiles) with credentials. If you request a specific profile and its credentials are missing, CodeNinja stops rather than switching providers.

Here's how to go from a question to a plan in a CLI project:

```text
ask> Where does this project parse command-line arguments?
ask> /plan
plan> Plan a --verbose flag that prints each file as it's processed.
```

If the agent writes a plan, it asks whether to implement it. Use `/diff` to review the changes.

### Modes

Choose `--mode ask`, `--mode plan` or `--mode edit` at startup. In a session, type `/ask`, `/plan` or `/edit`, or press Shift+Tab to cycle through them.

| Mode | Where `Write`, `Edit` and `Delete` can change files | Shell commands |
|---|---|---|
| `ask` (default) | Nowhere | [Allowed read-only commands](#shell-tool) |
| `plan` | `.agents/plans/` in the project | [Allowed read-only commands](#shell-tool) |
| `edit` | Project and [added directories](#additional-directories) | Any command, without confirmation |

At `Implement in edit mode?`, press Enter to accept, type instructions to accept with changes, or type `n` to stay in plan mode. Accepting switches subsequent prompts to edit mode too.

**Modes are not a sandbox.** Read tools can open files outside the project. Write checks don't resolve symlinks, and shell commands in edit mode aren't confined to the project. Use an isolated environment for untrusted code.

### Interactive input

| Shortcut | Action |
|---|---|
| `/` or `@` | Find a command or skill, or insert a project file path. Use the arrow keys to select, Tab to accept and Esc to dismiss. |
| Up / Down | Recall previous prompts or return to your draft. |
| Shift+Enter or Ctrl+J | Insert a line break. Enter submits the whole prompt. |
| Ctrl+G | Finish the prompt in `$EDITOR` or `$VISUAL`. Save and exit to submit. |
| Ctrl+C | Cancel the current turn or clear the line. At an empty prompt, exit with status 1. |
| Ctrl+D on an empty line or `/exit` | End the session. CodeNinja prints the resume command for saved sessions. |

#### Mid-run steering and follow-up queueing

While the agent works, type to redirect the current turn at a tool-result boundary (`steer>`), or press Tab to queue a prompt for after the turn (`queue>`). Tab switches kinds, Enter submits and Esc discards the edit. **Ctrl+R** on an empty editor withdraws the newest undelivered message for editing.

After cancellation or failure, undelivered messages become [unsent drafts](docs/interactive-input.md). At the next empty prompt, Ctrl+R edits the oldest draft and Ctrl+X discards it. Nothing runs until resubmitted. Drafts stay in memory and clear on session change or exit.

### Scripts and one-shot runs

Pass `-p` (`--prompt`) or pipe a prompt to stdin. Use `--mode edit` explicitly for changes, even when resuming. One-shot runs default to ask mode and never offer to implement a plan.

```bash
codeninja -p "Review the current diff for missing tests"
codeninja --mode edit -p "Fix the failing parser test and rerun it"
codeninja -p "Explain the last commit" --output-format jsonl | jq -c .type
```

By default, stdout contains only the answer. Progress and errors go to stderr. Use [JSON Lines](docs/jsonl-output.md) for tool calls, results, usage and the final answer. Exit codes: `0` for success, `1` for failure or cancellation, `2` for usage, settings or prerequisite errors. A blocked tool call alone doesn't fail the run.

### Editors (ACP)

Use `codeninja acp --restricted` to connect an [ACP v1 editor](docs/acp.md) over local stdio. Launch in the exact workspace with a configured user profile. The adapter streams text and tool updates, supports cancellation and shares saved sessions with the CLI. Close the adapter before resuming the same session in a terminal.

New and loaded sessions default to ask mode. The editor cannot grant trust, raise permissions or start its own MCP servers through the adapter. ACP does not support Docker isolation and rejects isolation requests rather than falling back to local execution.

## Sessions

Run `codeninja --resume <id>` or type `/resume <id>` in the interactive prompt. Type `/resume ` to see recent sessions for this project. An interactive resume restores the last mode unless you pass `--mode`. Use `--profile` to resume with another model.

Histories are separate for trusted and restricted sessions and keyed by physical directory. Older sessions keyed by a symlink alias may not be visible. To resume, use the same trust level and make sure any added directories still have saved grants.

### Branch and recover

Use `/fork` to pick a completed turn (Enter cancels) or `/fork 3` to branch after reply 3. `/resume <id>` reopens either session. Both share the current files. A [conversation branch](docs/branching.md) starts a new usage total without copying active goals or additional directory grants. Use `/handoff` for fresh context with notes or `-w` for a separate Git worktree.

If resume reports damage, run `codeninja session recover <id>` in the same project and trust level. Review the [recovery preview](docs/session-recovery.md) and type `yes` to save a new ask-mode session. The source and workspace stay unchanged. Check for effects of omitted commands before continuing.

A normal stop without an answer or tool calls retries the pending request at most twice, within `tools.maxRepairs` (default 2; 0 disables repair), then fails. [Recovery and exit codes](docs/jsonl-output.md#empty-replies). If a trusted interactive session overflows, answer `y` to write a handoff without model notes and start fresh. Enter or `n` keeps the original session. Completed commands are not replayed.

### Session diff

In a trusted Git repository, `/diff` compares the working tree with its state when the session began, including untracked files but excluding ignored files. It includes changes by you, hooks and other tools. Resuming keeps the original comparison point.

Use `/diff last` or `/diff 3` to inspect one recorded interval. `/undo` previews the latest turn; `/rewind 3` previews turns 3 through the latest. Choose `files`, `conversation` (branch before the selected prompt), `both`, or **Enter to cancel**. The original conversation remains available.

File restore requires trusted edit mode and a verified chain of built-in writes. Conflicting or unattributed changes block restore. Shell commands, external services and unrecorded side effects aren't undone. Checkpoints retain private copies under `<id>.undo/` until removed. Stop other writers first and see [coverage, cleanup and recovery](docs/undo.md) before restoring.

### Worktrees

Use `-w` (`--worktree`, Git 2.31+) to work on a separate checkout and branch. Trust the source and target separately, using saved grants or explicit flags for each run:

```bash
codeninja --trust-project -w verbose --trust-worktree --mode edit -p "Add a --verbose flag and test it"
codeninja --trust-project -w verbose --trust-worktree --resume
```

CodeNinja reuses the named worktree or checks out the matching branch, creating it at `HEAD` if needed. The worktree has its own settings and sessions. Ignored files such as `.env` aren't copied.

On exit, CodeNinja keeps reused worktrees and those with changes, new commits or saved chat. It removes an unchanged worktree it just created, including ignored files, and deletes its new branch if it hasn't moved. Use Git to merge or remove worktrees you keep.

### Additional directories

In a trusted project, grant each additional directory separately with `codeninja trust grant ../shared` after reviewing it. Repeat `--add-dir ../shared` at startup or use `/add-dir <path>` in a session. `/add-dir` lists directories and `/add-dir remove <path>` removes one. Edit mode allows writes there. CodeNinja also reads `AGENTS.md` or, if absent, `CLAUDE.md` from added directories. They carry over on resume and handoff.

### Context

`/context` shows how much space instructions, tools and conversation history take. A `~` marks an estimate. The interactive prompt warns at 60% of the profile's `contextWindow` (`context.warnPercent`). Without a configured window, you'll see token counts but no percentages.

The experimental [model-facing meter](docs/model-meter.md) is separate from the terminal meter. Set `context.modelMeter` to `true` and restart to send one per-agent usage snapshot after each tool batch. It is off by default. Switching it off also stops replaying stored snapshots.

In a trusted `standard` session, set `context.archive` to `true` and restart to enable the `Context` tool. It can list, archive and page back older tool output. `/context` shows active and archived sizes; `/context reset` restores the full view. The transcript retains all stored output; a `.context` sidecar tracks accepted IDs. See [retention, rollback and handoff](docs/context-archive.md).

### Session usage

`/usage` shows reported tokens, weighted cache hits and estimated API cost for the main agent, children and total. Unlike `/context`, it measures past requests, including repairs and auxiliary checks. Resume restores `<id>.usage`; clear and handoff start fresh. This command makes no model request.

For estimates, add `"pricing": {"version":1,"input":2,"cachedInput":0.5,"output":10}` to a profile (USD per million tokens, optional `cacheWrite`). A provider's `usage.cost_usd` takes precedence. Missing prices, subscriptions, external runners and unavailable history can leave totals incomplete, not free. See [coverage and rates](docs/model-profiles.md#session-usage-and-api-pricing) and the additive [JSONL usage fields](docs/jsonl-output.md).

### Clear

`/clear` starts a new conversation with the same profile and mode. It drops the goal, added directories and chat, and releases sub-agents. It doesn't undo file changes or delete the old session. Use `/resume <id>` to return to it.

### Handoff

Use `/handoff` to continue a long task in a fresh session. CodeNinja writes the task, changes, commands, latest test output, plan and notes to `.agents/handoffs/`. Press `e` to edit the file, Enter to continue or `n` to stay. Your next prompt includes the handoff instead of the full history. The goal, directories and chat carry over, but sub-agents don't.

#### Automatic handoff

One-shot runs continue automatically if the provider rejects an oversized prompt, or if prompt usage grows beyond both the session's starting size and `context.handoffPercent` (default 80%). The latter requires a known window. `context.maxHandoffs` defaults to 3; set it to `0` to disable automatic handoffs. At the limit, an oversized-prompt rejection fails the run.

#### Reviewing handoffs

Interactive sessions list unreviewed automatic handoffs. `/handoff review <file>` opens one in your editor and marks it reviewed on a successful exit. Check for sensitive command output before sharing these files.

### Goals

`/goal <condition>` starts work immediately. After each successful turn, a separate model request checks whether to continue, stop because the goal is impossible, or report success. A goal doesn't change your mode.

```bash
codeninja --mode edit -p "/goal All parser tests pass and the new flag is documented"
```

There's no turn limit. Use an external timeout for unattended runs. Ctrl+C pauses the goal; the next prompt resumes checks. Type `/goal` to see progress or `/goal clear` to stop. Active goals survive resume. In scripts, an impossible or paused goal exits with status `1` and no final answer.

## Settings

CodeNinja reads these settings in order. Later values take precedence:

1. Built-in defaults.
2. User: `~/.config/codeninja/settings.json` (or `$XDG_CONFIG_HOME/codeninja/settings.json` with an absolute `XDG_CONFIG_HOME`).
3. Project: `.codeninja/settings.json` in the Git root, or the current directory outside Git.
4. Local to this checkout: `.codeninja/settings.local.json`.
5. Command line: `--profile` and `--effort`.

At each level, `.jsonc` replaces `.json` if both exist. Both allow comments but not trailing commas. The first settings load creates a missing user file with profiles and defaults. Upgrades leave existing files alone.

Objects merge by key. Profiles, providers and server definitions with the same name replace the entire earlier definition. Lists usually replace earlier lists. Hook lists combine, and projects can add to, but can't remove, sensitive-file patterns or denied providers.

### Changing settings in the REPL

`/config` (or `/settings`) lists editable keys, values and their sources. For example:

```text
/config context.warnPercent
/config context.warnPercent 70
/config search.respectIgnore true --project
/config search.respectIgnore --unset --project
```

Changes go to the user file unless you add `--project` or `--local`. Most apply on restart. The context warning, `handoff.testCommands`, `hooks.maxStopContinuations` and `editor.variable` change immediately. Edit profiles, providers and hook lists in the file itself.

## Model profiles

A profile names a model and its provider. Use `/profile` to see the current profile, `/profile <name>` to switch, or `/config defaultProfile "Kimi K3"` to save a default. See [shipped profiles and credentials](docs/model-profiles.md) for the full list.

```bash
codeninja profiles            # effective configuration
codeninja profiles defaults   # shipped profiles as JSON
codeninja providers defaults  # built-in endpoints and authentication
```

### Reasoning effort

`/effort` lists the current model's levels. Use `/effort high` for this session, `/effort default` to reset, `--effort high` for one run or `/config effort high` for future runs. Choose a level the profile supports.

### Providers

A provider supplies `endpoint`, `apiKey`, `protocol` and, for ChatGPT, `auth` instead of a key. Use `${VAR}` references for credentials. Provider names are case-sensitive. Overriding one redirects **every profile** that uses it.

#### Custom providers

For example, to use an international Moonshot key instead of the built-in China endpoint, add a provider and profile to your settings:

```json
{
  "providers": {
    "moonshot-ai": {
      "endpoint": "https://api.moonshot.ai/v1",
      "apiKey": "${MOONSHOT_API_KEY}"
    }
  },
  "profiles": [
    {
      "name": "kimi-intl",
      "type": "main",
      "provider": "moonshot-ai",
      "model": "kimi-k3",
      "promptVariant": "kimi",
      "sampling": { "temperature": 1, "topP": 0.95 }
    }
  ]
}
```

The default protocol, `chat-completions`, uses `/chat/completions`. CodeNinja appends the protocol's path unless the endpoint already ends with it.

#### The `responses` protocol

Use `"protocol": "responses"` for OpenAI Responses (`/responses`). Supply an API key or set `"auth": "chatgpt"` for subscription access. Never send subscription credentials to an endpoint you don't trust.

#### The `anthropic` protocol

Use `"protocol": "anthropic"` for the Messages API (`/v1/messages`). Without an explicit endpoint, CodeNinja uses `ANTHROPIC_BASE_URL` or `https://api.anthropic.com`. Set the base URL without `/v1`. See [Claude profile options](docs/model-profiles.md#the-claude-profiles).

### Profile fields

Each object in the `profiles` array needs a unique `name` (case-insensitive), `type` (`main` or sub-agent-only `sub`), `provider` and `model`. [Harness profiles](#harness-profiles) can omit `model` to use the CLI default.

| Optional fields | Purpose |
|---|---|
| `effort` | Available levels, default first, e.g. `high\|medium\|low`. |
| `cost`, `description` | Routing hints. Cost is `subscription`, `economy`, `standard` or `premium`. |
| `sampling` | `temperature`, `topP` and `topK` when supported. |
| `promptVariant`, `editFormat` | System prompt name (default `default`) and edit format (`searchReplace` only). |
| `contextWindow`, `loopLimit` | Context size in tokens and maximum consecutive identical tool calls. Both take positive integers. |
| `extras` | Provider-specific request fields and headers. These can override defaults. |

Upgrading from an older `profiles` object? Start with the array from `codeninja profiles defaults`. Move each old key to `name`, rename `modelId` to `model` and `reasoningEffort` to `effort`, and move connection details to `providers`.

### Sign in with ChatGPT

OpenAI doesn't officially support this login for third-party tools. It may stop working.

```bash
codeninja login chatgpt          # add --device for a headless machine
codeninja login status
codeninja --profile chatgpt/gpt-6.1-sol
```

CodeNinja stores its credentials in `~/.local/state/codeninja/auth.json` or `$XDG_STATE_HOME/codeninja/auth.json`. It can also reuse an unexpired Codex CLI sign-in from `$CODEX_HOME/auth.json` (default `~/.codex/auth.json`), but can't read the OS keyring. `codeninja logout chatgpt` removes only CodeNinja's credentials. A valid Codex login remains usable.

### Prompts

Put project instructions in `AGENTS.md` at the root. CodeNinja falls back to `CLAUDE.md` there and also reads `~/.claude/CLAUDE.md`.

To customize a model's system prompt, set `promptVariant` to the name of a Markdown file without `.md`. CodeNinja looks in `.codeninja/prompts/`, then the user config directory's `prompts/`, then its built-ins. An empty file overrides the default too.

```bash
codeninja prompt list
codeninja prompt show glm
codeninja prompt edit glm --project
codeninja prompt reset glm     # overwrites the user copy only
```

Set a profile's `"promptVariant": "descriptive"` to describe capabilities without prescribing a workflow. [Scripted comparisons](docs/model-profiles.md#descriptive-prompt-experiment) check the setup only. Live quality is not evaluated and no shipped profile changed.

## Tools

### Harness presets

Use `--harness lean` or `"harness": {"preset":"lean","repoMapTokens":256}` to narrow the selected tools without changing model or permissions. `standard` is the default. `lean` selects the active shell, Read, Grep, Edit and Write with up to 512 map tokens. `custom` takes a list of built-ins. `minimal` exposes only Bash and no map; it requires trusted [Docker execution](docs/isolation.md). Trust and mode gates still apply. Check `/context` for the effective [preset and limits](docs/model-profiles.md#harness-presets).

### Shell tool

`tools.shell` selects `bash` or `powershell` at startup. Each command runs in a fresh shell in the project root with stdin closed. Ask and plan modes check `tools.bash.readOnlyPrefixes` or `tools.powershell.readOnlyPrefixes`.

A shell call's `timeout` is a positive integer in **milliseconds**: `2000` for a probe or `300000` for a build. Omit it for `120000` ms. `tools.bash.timeout` and `tools.powershell.timeout` cap even that default in **seconds** (600 each), so a request for `900000` ms gets 600 seconds. A timeout reports the effective duration and partial output; Ctrl+C cancels the command instead. [Shell timeout details](docs/shell-timeouts.md).

`tools.timeoutSeconds` defaults to 120 for ordinary tools such as MCP, not running shell commands. LSP, agents and questions have separate rules. `tools.maxIterations` can cap tool rounds per turn; the default is unlimited.

### Sensitive files

Text searches include ignored files by default. Set `search.respectIgnore` to `true` to honor repository ignore rules. `Search`, `Grep` and `Glob` withhold `.env*`, `*.pem`, `*.key`, `*.pfx`, `id_*`, `.npmrc`, `secrets.*` and `auth.json`. The templates `.env.example`, `.env.sample` and `.env.template` are exceptions.

Add patterns by filename or project-relative path:

```json
{ "search": { "sensitiveFiles": ["*.secret", "config/credentials/**"] } }
```

This reduces accidental exposure. It doesn't prevent an explicit `Read` or shell command from accessing secrets.

### Tool output truncation

For most results over `tools.maxResultChars` (default 10,000), the model gets an excerpt and a path to the saved output in the [session folder](#logging). Shell and `Grep` output is capped at one million characters even on disk. `Read` with `full: true` bypasses truncation but fails above `tools.read.maxFullChars` (default 100,000). Use `offset` and `limit` for smaller sections.

### LSP

Install a [language server](docs/lsp.md) for definitions, references and call hierarchies in C#, Go, Python, Rust or JavaScript/TypeScript. Servers start on first use. Check `lsp.timeout` (60 seconds by default) if a large project times out while loading.

### Adding and removing MCP servers

`mcp.exposure` defaults to `direct`. Set `"mcp": {"exposure":"discovery"}` and restart to send only `McpDiscover` and `McpCall` instead of every MCP schema. [On-demand discovery](docs/mcp.md#on-demand-discovery) uses the same server startup, operation permissions and canonical hook names.

Run `codeninja mcp list` or `/mcp list` to see configured servers. Use `add` or `remove`, then restart. See [MCP configuration and permissions](docs/mcp.md) for local and HTTP examples. Project `.mcp.json` takes precedence over settings files.

### Hook lists

Hooks run shell commands on session events. CodeNinja also imports hooks from user and project `.claude/settings.json` and project `.claude/settings.local.json` unless `claude.hooks` is `false`.

For example, to run your own script before Bash calls:

```json
{
  "hooks": {
    "PreToolUse": [{
      "matcher": "Bash",
      "hooks": [{ "command": "bash .codeninja/hooks/check-bash.sh", "timeout": 10 }]
    }]
  }
}
```

Matching commands run in parallel with `bash -c` in the project root. The timeout defaults to 60 seconds. A matcher is a case-insensitive regular expression for the whole tool name, session source or agent type. Omit it to match everything.

#### Hook input and output

Each command receives one JSON object on stdin with `hook_event_name`, `session_id`, `transcript_path`, `cwd` and `permission_mode`.

| Event | Additional input | What a denial does |
|---|---|---|
| `SessionStart` | `source`: `startup`, `resume` or `clear` | Ignored. |
| `UserPromptSubmit` | `prompt` | Stops the prompt before it reaches the model. |
| `PreToolUse` | `tool_name`, `tool_input` | Blocks the call. A hook can't override a mode restriction. |
| `PostToolUse` | Tool name, input and `tool_response` | Adds a reason to the result. It can't undo the call. |
| `Stop`, `SubagentStop` | `stop_hook_active`; child hooks include agent details | Continues the turn with the reason, up to `hooks.maxStopContinuations` (default 3). |

Exit `2` to deny with a reason on stderr. On exit `0`, print only a JSON object such as `{"decision":"deny","reason":"Run the tests first"}`. Other exit codes and timeouts don't block the action.

`deny` beats `ask`, which beats `allow`. **`ask` uses `hooks.askDefault` (`allow` by default), not an interactive confirmation.** Use `additionalContext` to supply context or `updatedInput` to replace all arguments before a tool runs. CodeNinja checks replacement arguments again.

## Skills

A skill is a reusable set of instructions. For example, save this as `.agents/skills/review-guide/SKILL.md`:

```markdown
---
name: review-guide
description: Check a change for missing tests
---
Read the diff. For each changed behavior, identify the test that covers it or describe the missing case.
```

Run `/review-guide` with optional instructions, or let the model choose the skill. The name must match the folder and use lowercase letters, digits and single hyphens between words.

CodeNinja looks in project `.agents/skills`, project `.claude/skills`, the user config directory's `skills/` and `~/.claude/skills`, in that order. The first valid match wins. Restart or resume after adding a skill. Set `claude.skills` to `false` to skip both Claude directories.

## Delegating to a sub-agent

Ask CodeNinja to split independent work, for example: `Have one agent review the API changes and another check test coverage. Compare their findings.` The `Agent` tool can run these tasks in parallel. Each child returns its answer to the parent and can't delegate further.

By default, a child gets the task and project instructions without the parent's conversation. Set `context: fork` to include the conversation so far. The child inherits the parent's mode and can restrict it further. `writeScope` limits `Write`, `Edit` and `Delete` to project-relative globs. It doesn't restrict shell commands.

Define a reusable type in `.agents/agents/reviewer.md`:

```markdown
---
name: reviewer
description: Review changes for correctness and missing tests
mode: ask
context: fresh
tools: [Read, Glob, Grep, Search]
---
Report concrete issues with file paths and line numbers.
```

Types load from project `.agents/agents`, project `.claude/agents`, `~/.agents/agents` and `~/.claude/agents`, in that order. `claude.agents: false` skips the Claude directories. Tool names are case-sensitive.

A call's `model` overrides the type's profile. Otherwise [Jev](#jev-decisions) can choose a profile, with the parent's profile as fallback. Use `agents.routing.deniedProviders` to exclude providers and external runners from delegation.

### Asking questions

A CodeNinja child can call `RequestInput`. A separate request using the main agent's history tries to answer. If it needs your decision, an interactive [question pane](#the-question-pane) can ask you. Without a pane, the child gets the recommended default or decides for itself.

### External runners: `claude`, `agy`, `codex` and `opencode`

Install the CLI on `PATH` and sign in with it. Set `runner: agy`, for example, in an agent type to use that CLI's own model names, tools and credentials.

**In edit mode, external runners bypass approval prompts.** In ask and plan modes, CodeNinja requests the CLI's read-only or plan mode. CodeNinja's tool hooks and write checks don't run inside another CLI. Runners reject forks and edit-mode write scopes. Only `claude` accepts a type's tool list.

#### Harness profiles

The shipped `sub` profiles `claude`, `agy`, `codex` and `opencode` let the agent select a CLI by profile name without a custom type. A harness profile can set only `name`, `type`, `provider`, `model`, `effort`, `cost` and `description`.

#### Forcing sub-agents onto a runner

Use `agents.runners` to override a type's runner. A named entry beats `*`. For example, send reviewers to Agy and otherwise use CodeNinja:

```json
{ "agents": { "runners": { "*": "codeninja", "reviewer": "agy" } } }
```

Changing runtimes drops the type's `model` and `effort`. Selecting a harness profile still launches its CLI even when the runner setting is `codeninja`.

#### Interactive Claude children

With `agents.claude.interactive` and `tmux.enabled` on, interactive sessions outside Windows can run Claude Code in a pane you can type into. These children join session chat and close after `agents.claude.idleMinutes` (default 30) of inactivity. Other sessions use print mode.

## Session chat

The main agent and CodeNinja children share `ChatPost` and `ChatRead`. Mentions can wake idle agents without interrupting running ones. In interactive sessions, while main waits for `Agent` calls, a tool-free side fork can answer `@main` questions in chat. It groups nearby mentions from active children and can skip status updates. When the last asking child finishes, CodeNinja cancels the pending reply. Main sees the messages and any posted reply when it resumes. For a decision needed before continuing, a child should use `RequestInput`.

Each prompt or operator post allows up to `chat.maxWakeRuns` wakeups (default 10), including one per batch of agent mentions sent to a side fork. In one-shot runs, main receives messages with tool results but never wakes or starts a side fork for a mention.

Chat and question forks keep main's tool definitions and tool choice so providers can reuse the cached prompt. CodeNinja never runs tools for these forks and rejects replies containing tool calls.

Chat and question records live in `.codeninja/chats/<sessionId>.jsonl` in the project. Keep them out of version control.

### Sub-agents in tmux panes

Start CodeNinja inside tmux 2.6+ with `tmux.enabled` set to `true` to see each child's work in a separate pane. Interactive sessions also get chat and question panes.

### The chat pane

Type `@agent-1 What did you find?` to reach a child. Mention `@main` or omit the mention for a side reply without tools. Use the main prompt to assign work.

### The question pane

Enter an option number or your own answer. After `agents.questions.timeoutMinutes` (default 7), the child uses the recommendation or makes its own decision. `agents.questions.maxPerWindow` limits interruptions to three per prompt or chat post by default.

### The tmux status pane

Set `tmux.statusPane` to `true` for a two-line session and context display. It works independently of `tmux.enabled`.

### Herdr

Inside [Herdr](https://herdr.dev), interactive sessions report whether they're working, idle or blocked. Set `herdr.enabled` to `false` to opt out.

## Jev decisions

Jev is an optional TypeSafe service that can rank search results and choose a model for a sub-agent. It's off by default. Only you can [enable Jev in your user settings](docs/jev.md#turning-jev-on-and-off). Review [what CodeNinja sends to TypeSafe](docs/jev.md) first: it can include prompts, code snippets, paths, tool inputs and questions.

## Logging

Sessions live under `~/.local/state/codeninja/sessions/` or `$XDG_STATE_HOME/codeninja/sessions/`, grouped by project. Each session has a transcript (`<id>.jsonl`).

The **session diagnostics log** is always on. Check `<id>.log.jsonl` for startup, provider, skill and agent warnings. Filter by `kind`: `settings-warning`, `baseline-warning`, `startupLoadFailed`, `startup-note`, `repoMapFailed`, `skill-warning`, `agent-warning`, `agent-resolution`, `agent-runner`, `agent-route`, `provider`, `cache`, `retry`, `recovery`, `loop`, `hook`, `mcp`, `jev`, `tmux`, `chat`, `herdr` and `question`, each described where its feature is implemented in [DiagnosticEvents.cs](src/CodeNinja/Config/DiagnosticEvents.cs).

For one log across runs, set `logging.file` to an absolute path or a path starting with `~/` in user settings. `logging.logLevel.default` defaults to `Information`. Treat logs, transcripts and saved tool output as private: they can contain prompts, code and secrets. CodeNinja doesn't delete saved tool output automatically.

## Running the tests

Install `jq`, Python 3.11+ with SQLite and `pwsh` for full coverage in addition to the [prerequisites](#prerequisites). From the repository root, run:

```bash
tests/run-all.sh
```

This builds with warnings as errors, runs the .NET and offline evaluation tests, installs the local package under `e2e-out/tools/` and runs the harness self-tests. Use `--no-tool` to skip packaging, `--aot` to test a native build or `--docker` to build the end-to-end image.

[Outcome evaluations](tests/evals/README.md) grade the resulting workspace or answer, not the sequence of tools. After a Debug build, run `python3 -B tests/evals/run.py offline --out tests/evals/out/demo` for six paired tasks and JSON/Markdown reports. The scripted provider tests the evaluator, not model quality. Live trials require a separate explicit selection and never run in normal CI.

Contributor guides: [Architecture](docs/architecture.md) · [End-to-end tests](tests/e2e/README.md) · [Model evaluation](docs/success-signal.md) · [Tree-sitter grammars](docs/tree-sitter-grammars.md) · [Publishing a release](docs/release.md)
