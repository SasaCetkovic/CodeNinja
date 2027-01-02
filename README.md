# CodeNinja

CodeNinja is a terminal coding agent. Start a session to explore a repo, plan changes or edit files. For scripts, pass a single prompt.

[Installation](#installation) | [Usage](#usage) | [Sessions](#sessions) | [Settings](#settings) | [Models](#model-profiles) | [Sub-agents](#delegating-to-a-sub-agent) | [Tests](#running-the-tests)

## Prerequisites

Works on Linux, macOS, Windows, and WSL. You'll need:

- The .NET 11 SDK to build and install (the packaged tool needs the .NET 11 runtime)
- Git, Bash, and ripgrep (`rg`) 15+ on `PATH`, using absolute `PATH` entries
- Zsh (`zsh`) if you use the Zsh tool (default on macOS)
- PowerShell 7.6+ (`pwsh`) if you use the PowerShell tool (default on Windows)

On native Windows, install Git for Windows. Hooks need Bash even when the agent runs PowerShell, and CodeNinja won't use WSL's `bash.exe`. Editor actions that rely on `/bin/sh` (`Ctrl+G`, prompt editing, and handoff review) don't work on native Windows, and ChatGPT sign-in falls back to a device code.

## Installation

Download `codeninja.1.0.0.zip` from [GitHub Releases](https://github.com/SasaCetkovic/CodeNinja/releases) and unzip it into `./nupkg`. To build the portable tool package yourself, run `dotnet pack src/CodeNinja -c Release -o ./nupkg` from the repo root instead. A first source build needs NuGet and GitHub access for the [pinned grammar inputs and generator](docs/tree-sitter-grammars.md#generating-razor-and-swift).

Install the global tool:

```bash
dotnet tool install -g codeninja --source ./nupkg
codeninja --version
```

Pass `--source` instead of `--add-source` so `dotnet` only pulls from `./nupkg`. Run `dotnet tool uninstall -g codeninja` before reinstalling the same version. Direct NuGet.org installs (`dotnet tool install -g codeninja --version 1.0.0`) only work for releases published there. If you want a standalone binary without a separate .NET runtime, see the [Native AOT guide](docs/native-aot.md).

## Usage

Unfamiliar checkouts start restricted: press Enter to stay restricted, type `once` for this run, or type `trust` to remember the directory. In scripts, pass `--trust-project` only for reviewed repos, or `--restricted` to override a saved grant. Manage saved grants with `codeninja trust [status|grant|revoke] [directory]`.

Restricted sessions only expose local file tools and ignore project settings and instructions. Trusted projects can redirect credentials or run programs even in ask mode ([security guide](docs/security.md)). To keep execution off your host, build the [Docker worker](docs/isolation.md) and run `codeninja isolated --proxy-port 8080 --model local-coder` against an approved local gateway and a dedicated, secret-free workspace. The launcher checks mount paths after resolving links, including macOS system directories under `/private/var`. Setup failures never fall back to local execution.

Run `codeninja profiles` to check which credentials each model needs. Export a provider key (like `ANTHROPIC_API_KEY`) or [sign in with ChatGPT](#sign-in-with-chatgpt), then start a session:

```bash
codeninja --profile "Claude Haiku 5.5"
```

Running bare `codeninja` picks your default profile or the first [main profile](docs/model-profiles.md#shipped-profiles) with credentials. If you ask for a specific profile whose credentials are missing, CodeNinja exits instead of switching providers.

Going from a question to a plan looks like this:

```text
ask> Where does this project parse command-line arguments?
ask> /plan
plan> Plan a --verbose flag that prints each file as it's processed.
```

When the agent writes a plan, it asks whether to implement it. Run `/diff` afterward to review what changed.

### Modes

Pick `--mode ask`, `--mode plan`, or `--mode edit` at startup, or switch inside a session with `/ask`, `/plan`, `/edit`, or `Shift+Tab`. If the harness excludes `Write`, `Shift+Tab` skips plan mode.

| Mode | Where `Write`, `Edit`, and `Delete` can change files | Shell commands |
|---|---|---|
| `ask` (default) | Nowhere | [Allowed read-only commands](#shell-tool) |
| `plan` | `.agents/plans/` in the project | [Allowed read-only commands](#shell-tool) |
| `edit` | Project and [added directories](#additional-directories) | Any command, without confirmation |

At `Implement in edit mode?`, press Enter to accept (keeping later prompts in edit mode too), type adjustments to accept with changes, or enter `n` to stay in plan mode.

**Modes are not a sandbox.** Read tools can open files outside the project, write checks don't resolve symlinks, and edit-mode shell commands aren't confined to the project. Use an isolated environment for untrusted code.

### Interactive input

| Shortcut | Action |
|---|---|
| `/` or `@` | Find a command or skill, or insert a project file path (arrows select, Tab accepts, Esc dismisses). Use AltGr if your keyboard layout requires it. |
| Up / Down | Recall previous prompts or return to your draft. |
| Shift+Enter or Ctrl+J | Insert a newline; Enter submits. |
| Ctrl+G | Edit the prompt in `$EDITOR` or `$VISUAL`; save and exit to submit. |
| Ctrl+C | Cancel the current turn or clear the line; at an empty prompt, exit with status `1`. |
| Ctrl+D (empty line) or `/exit` | End the session and print the resume command if saved. |

Suggestions fit below the prompt. In a one-row pane, Enter submits the typed text without accepting a hidden suggestion. File suggestions load in the background. Discovery has a two-second deadline; filtering a large file list can finish later.

While a turn runs, type a steer (`steer>`) or press `Tab` to queue a follow-up (`queue>`). With bracketed paste, you can paste multiple lines directly into `steer>` and edit them before pressing Enter. If a queued command switches sessions mid-paste, the whole draft is discarded. Queue and delivery notices show the full steer, including in scrollback. Match the number in `[#1] steer queued` or `[#2] follow-up queued` to its `delivered` notice. Delivery means the message entered the transcript or a local command was dispatched, not that the work succeeded.

**Waiting on several agents?** Press Enter in `steer>` to reach main [while the children keep working](docs/interactive-input.md#when-main-is-waiting-for-parallel-agents). For a parallel batch of `Agent` calls, main gets completed answers and a receipt for each agent still running. Main can reply and use available chat tools now. Other tools wait until the remaining answers arrive together in an extra model request. Mixed tool batches, single calls and matching `Agent` post-hooks still wait for normal completion.

Press `Ctrl+R` on an empty line to recall undelivered messages, or to edit [unsent drafts](docs/interactive-input.md) after a failed or cancelled turn or a paused or impossible goal. Interrupted edits return at successive prompts, oldest first.

### Scripts and one-shot runs

Pass `-p` (`--prompt`) or pipe a prompt on stdin. One-shot runs default to ask mode and never offer to implement plans, so pass `--mode edit` explicitly for changes, even when resuming.

```bash
codeninja -p "Review the current diff for missing tests"
codeninja --system-prompt 'Answer in Spanish.' -p 'Explain the entry point.'
codeninja --mode edit -p "Fix the failing parser test and rerun it"
codeninja -p "Explain the last commit" --output-format jsonl | jq -c .type
```

`--system-prompt <text>` replaces the whole system message for this invocation, including the usual project instructions, skill catalog and repo map. It doesn't replace the user prompt, conversation history or turn context, and it doesn't change [trust or permissions](docs/security.md). Pass it again on resume. Use literal text, not a filename or a secret. For [Docker](docs/isolation.md), put it after `isolated`.

Stdout holds only the answer; progress and errors go to stderr. Use `--output-format jsonl` for [JSON Lines](docs/jsonl-output.md) events. Without a prompt or redirected stdin, JSONL mode exits `2` before creating a worktree or starting Docker. Exit codes are `0` for success, `1` for failure or cancellation, and `2` for usage, settings, or prerequisite errors (a blocked tool call alone doesn't fail the run).

### Editors (ACP)

Run `codeninja acp --restricted` from your exact workspace with a configured user profile to connect an [ACP editor](docs/acp.md) over stdio. CodeNinja selects v1 even when an editor requests v2, so the editor must support v1. Sessions default to ask mode and share CLI history, so close the adapter before resuming the same session in a terminal. Editors can't grant trust, raise permissions, start MCP servers, or use Docker isolation through the adapter.

## Sessions

Reopen a session with `codeninja --resume <id>` or `/resume <id>` (type `/resume ` to list recent sessions here). Bare `--resume` opens the latest session. Interactive resume keeps your previous mode unless you pass `--mode`; `--profile` switches models. Explicitly blank IDs or profile names exit `2` rather than selecting a default. Trusted and restricted histories are separate and keyed by physical directory, so resume at the same trust level with valid grants for any added directories.

**Moved or renamed the project?** From the new root, run `codeninja --resume <old-id> --moved-from /absolute/old/project` once at the original trust level. This [copies the conversation](docs/session-recovery.md#resume-after-moving-a-project) into a new session in ask mode. It leaves the original intact and doesn't transfer trust, goals, chat or undo history. Use `--resume <new-id>` next time.

Run `/clear` to start fresh with the same profile and mode. It drops the goal, added directories, chat, and sub-agents without touching your files or the previous session.

### Branch and recover

Use `/fork` (or `/fork 3`) to create a [branch](docs/branching.md) after a completed turn. Both sessions share your working tree, while the branch starts with fresh usage totals and drops goals and added directory grants.

If resume reports damage, run `codeninja session recover <id>` in the same project and trust level to preview and save an ask-mode copy without modifying the source or workspace ([recovery guide](docs/session-recovery.md)); check for effects of omitted commands before continuing. [Empty replies](docs/jsonl-output.md#empty-replies) retry automatically, and trusted interactive sessions offer a quick handoff if context overflows.

CodeNinja [adjusts rejected requests](docs/jsonl-output.md#request-recovery) within `tools.maxRepairs` (default `2`). For example, it can omit an unsupported sampling option, ask the model to correct malformed tool arguments, or respond to a Responses `invalid_prompt` policy error by asking once for only permissible work and safe alternatives. It keeps your instructions and completed tool results. Unknown errors, missing credentials and refusals don't trigger these retries.

### Session diff

In a trusted Git repo, `/diff` compares the working tree against session start (including untracked files, excluding ignored ones), and `/diff last` or `/diff 3` shows a single turn. Turn checkpoints exclude sensitive paths, including Unicode spelling variants and, on macOS, aliases such as `Straße` and `STRASSE`. These extra exclusions don't apply to search or bare `/diff`.

`/undo` previews undoing the latest turn and `/rewind 3` previews turns 3 onward: restore `files`, branch `conversation`, do `both`, or press Enter to cancel. File restore requires trusted edit mode, stops on conflicting edits, and only reverses built-in writes, never shell commands or external side effects. Stop other writers first and read the [undo guide](docs/undo.md).

### Worktrees

Pass `-w` (`--worktree`, Git 2.31+) for a separate checkout and branch, trusting source and worktree separately:

```bash
codeninja --trust-project -w verbose --trust-worktree --mode edit -p "Add a --verbose flag and test it"
codeninja --trust-project -w verbose --trust-worktree --resume
```

CodeNinja reuses the named worktree or checks out the branch (creating it at `HEAD` if needed) with its own settings and sessions; ignored files like `.env` aren't copied. Reused worktrees and any with changes, commits, or saved chat stay on disk for you to manage with Git. Newly created unchanged worktrees (including ignored files inside them) and unmoved branches are removed on exit. CodeNinja keeps the worktree if its [passive Git check](docs/security.md#passive-git-inspection) sees changes, even when `git status` is clean after line-ending conversion. On Windows, keep checkout and state paths short enough for Git for Windows to open the worktree and its object directory.

### Additional directories

In a trusted project, grant each extra folder first (`codeninja trust grant ../shared`), then pass `--add-dir ../shared` or run `/add-dir <path>` (`/add-dir` lists them and `/add-dir remove <path>` removes one). Edit mode allows writes there, CodeNinja loads `AGENTS.md` (or `CLAUDE.md`) from them, and they carry over on resume and handoff.

### Context

`/context` breaks down token usage (`~` means an estimate) and warns at `context.warnPercent` (default `60%` of `contextWindow`). Two opt-in settings require a restart: `context.modelMeter` shares per-agent usage with the model ([model meter](docs/model-meter.md), experimental), and `context.archive` enables the `Context` tool and `/context reset` in trusted `standard` sessions ([context archive](docs/context-archive.md)). A reset affects future requests, not views already in use.

### Session usage

`/usage` reports tokens, cache hits, and estimated API cost across main and child agents without calling a model (restored on resume; reset by `/clear` and `/handoff`). Chat Completions and Responses keep the last reported value of each cumulative counter, including on failed streams. Add profile `pricing` for estimates; a provider's `usage.cost_usd` takes precedence, and missing rates, subscriptions, or external runners can leave totals incomplete. See [pricing](docs/model-profiles.md#session-usage-and-api-pricing) and [JSONL usage](docs/jsonl-output.md).

### Handoff

`/handoff` writes the task, changes, commands, latest test output, plan and model notes to `.agents/handoffs/`. It asks the model for notes **before** offering a fresh session, even if you decline. Use `/handoff skip-notes` to build the file locally without that model request.

For either command, `e` edits the file, Enter starts fresh and `n` stays in the original session with the file saved. If you continue, your next prompt sends the handoff. Your goal, added directories and chat carry over; sub-agents and file claims don't.

#### Automatic handoff

One-shot runs hand off when the provider rejects an oversized prompt. With `contextWindow` set, they also hand off when the prompt grows past both its starting size and `context.handoffPercent` (default 80%). Set `context.maxHandoffs` to change the limit (default 3) or `0` to disable automatic handoffs. Once you reach the limit, an oversized prompt fails the run.

#### Reviewing handoffs

Interactive sessions list unreviewed handoffs. `/handoff review <file>` opens one in your editor and marks it reviewed when the editor exits successfully. Check for sensitive output before sharing.

### Goals

`/goal <condition>` starts right away and checks after each turn whether to continue, stop as impossible, or report success. It doesn't change your mode.

```bash
codeninja --mode edit -p "/goal All parser tests pass and the new flag is documented"
```

There's no turn limit, so use an external timeout for unattended runs. `Ctrl+C` pauses the goal until your next prompt; `/goal` shows progress and `/goal clear` stops it. Goals survive resume; in scripts, paused or impossible goals exit `1` with no final answer.

## Settings

See [`settings.default.jsonc`](settings.default.jsonc) for the complete annotated settings reference, including shipped profiles and providers. CodeNinja doesn't load this reference automatically. Copy the keys you want into your `settings.jsonc`; copying the whole file pins the listed defaults.

Settings load in this order, with later entries winning:

1. Built-in defaults
2. User: `~/.config/codeninja/settings.json` (or `$XDG_CONFIG_HOME/codeninja/settings.json` when absolute)
3. Project: `.codeninja/settings.json` in the Git root, or the current directory outside Git
4. Local checkout: `.codeninja/settings.local.json`
5. CLI flags: `--profile` and `--effort`

At any level, `.jsonc` overrides `.json` (comments allowed, no trailing commas). First run writes a starter user file, and upgrades leave existing files alone. Objects merge by key, named profiles, providers, and MCP servers replace earlier ones, and lists replace earlier lists except hooks (which combine) and `sensitiveFiles` / `deniedProviders` (projects can only add entries).

### Changing settings in the REPL

Run `/config` (or `/settings`) to view and edit keys in your user file, or add `--project` or `--local`:

```text
/config context.warnPercent
/config context.warnPercent 70
/config search.respectIgnore true --project
/config search.respectIgnore --unset --project
```

Most changes need a restart. `context.warnPercent` applies live; `handoff.testCommands`, `hooks.maxStopContinuations`, and `editor.variable` apply live only in trusted sessions. Edit profiles, providers, and hook lists directly in the file.

## Model profiles

A [profile](docs/model-profiles.md) pairs a model with a provider. Use `/profile` to check the current profile. Type `/profile ` with a trailing space for suggestions, `/profile <name>` to switch, or `/config defaultProfile "Kimi K3.1 Pro"` to set a default.

CodeNinja loads built-in providers on every start but copies the starter profiles only when creating your user file. To adopt a new profile, copy it from `codeninja profiles defaults`. OpenAI and OpenRouter come with provider settings only; add your own profiles to use them.

```bash
codeninja profiles            # effective configuration
codeninja profiles defaults   # shipped profiles as JSON
codeninja providers defaults  # built-in endpoints and authentication
```

### Reasoning effort

`/effort` lists the levels your model supports. Use `/effort high` for this session, `/effort default` to reset, `--effort high` for one run or `/config effort high` for future runs.

### Providers

Provider names are case-sensitive. Overriding one redirects every profile that uses it. The default protocol is `chat-completions`. CodeNinja appends the protocol path (such as `/chat/completions`) if it's missing, keeping any query parameters at the end.

#### Custom providers

To use Moonshot's international API instead of the built-in China endpoint, add a provider and profile to your settings:

```json
{
  "providers": {
    "moonshot-ai": { "endpoint": "https://api.moonshot.ai/v1", "apiKey": "${MOONSHOT_API_KEY}" }
  },
  "profiles": [{
    "name": "kimi-intl",
    "type": "main",
    "provider": "moonshot-ai",
    "model": "kimi-k3.1-pro",
    "promptVariant": "kimi",
    "sampling": { "temperature": 1, "topP": 0.95 }
  }]
}
```

#### The `responses` protocol

Set `"protocol": "responses"` for OpenAI's `/responses` API. Use an API key or `"auth": "chatgpt"` for subscription access.

#### The `anthropic` protocol

Set `"protocol": "anthropic"` for `/v1/messages`. The endpoint defaults to `ANTHROPIC_BASE_URL` or `https://api.anthropic.com`. Leave `/v1` off the base URL. See [Claude profiles](docs/model-profiles.md#the-claude-profiles).

### Profile fields

Each `profiles` entry needs a unique `name` (case-insensitive), `type` (`main` or `sub`), `provider`, and `model` ([harness profiles](#harness-profiles) may omit `model`). Optional fields include `effort` (default first, e.g. `high|medium|low`), `cost`, `description`, `sampling`, `promptVariant`, `editFormat`, `contextWindow`, `loopLimit`, and `extras` ([full reference](docs/model-profiles.md)).

Upgrading an older `profiles` object: start from `codeninja profiles defaults`, move old keys to `name`, rename `modelId`/`reasoningEffort` to `model`/`effort`, and move connection details to `providers`.

### Sign in with ChatGPT

OpenAI doesn't officially support this login for third-party tools, so it may stop working.

```bash
codeninja login chatgpt          # add --device on a headless machine
codeninja login status
codeninja --profile "GPT Astra"
```

Tokens are saved in `~/.local/state/codeninja/auth.json` (or `$XDG_STATE_HOME/codeninja/auth.json`). CodeNinja can also reuse an unexpired Codex CLI login from `$CODEX_HOME/auth.json` (default `~/.codex/auth.json`), though it can't read the OS keyring. `codeninja logout chatgpt` only clears CodeNinja's credentials and leaves a Codex login intact.

### Prompts

Put project instructions in `AGENTS.md` at the repo root (CodeNinja falls back to `CLAUDE.md` there and also reads `~/.claude/CLAUDE.md`). To customize a model's system prompt, set `promptVariant` to a filename without `.md` (checks `.codeninja/prompts/`, user `prompts/`, then built-ins; empty files override too), or use `"descriptive"` for a non-prescriptive prompt ([details](docs/model-profiles.md#descriptive-prompt-experiment)).

```bash
codeninja prompt list
codeninja prompt show glm
codeninja prompt edit glm --project
codeninja prompt reset glm     # overwrites the user copy only
```

## Tools

### Harness presets

Pass `--harness lean` or set `"harness": {"preset":"lean","repoMapTokens":256}` to limit available tools without changing permissions. Presets are `standard` (default), `lean` (shell, `Read`, `Grep`, `Edit`, `Write`), `custom` (explicit built-ins), and `minimal` (Bash only, needs trusted [Docker execution](docs/isolation.md)). Trust and mode gates still apply; check `/context` or see [harness presets](docs/model-profiles.md#harness-presets).

### Shell tool

CodeNinja picks one shell at startup: `zsh` on macOS, `powershell` on Windows, `bash` elsewhere. Set `tools.shell` to override it. Each command runs in a fresh shell at the project root with stdin closed. Tool activity shows [full commands](docs/shell-timeouts.md#command-display), including multiline scripts. Avoid putting secrets in commands: they can appear in scrollback or captured stderr.

[Zsh](docs/shell-timeouts.md#zsh-command-behavior) inherits CodeNinja's `PATH` and exported variables but skips user startup files. A pipeline reports its rightmost failure, even when the last command succeeds. Quote globs meant for tools like `git` and `rg`. On macOS, update any `Bash` hook matchers and tool lists to use `Zsh`, or keep Bash with `{"tools":{"shell":"bash"}}`.

Ask and plan mode check `tools.<shell>.readOnlyPrefixes` (for example, `tools.zsh.readOnlyPrefixes`). Per-call timeouts are positive numbers in milliseconds, rounded up to whole milliseconds (default `120000`) and capped by `tools.<shell>.timeout` in seconds (default `600`). `Ctrl+C` cancels a running command, allowing up to a second for process exit and output cleanup ([shell timeouts](docs/shell-timeouts.md)). Other tools like MCP use `tools.timeoutSeconds` (default `120` s), and `tools.maxIterations` caps tool rounds per turn (default unlimited). For both settings, `0` inherits the lower layer and negative values restore the default.

### Coordinated verification

[`Verify`](docs/verification.md) is off by default. In a trusted project, set `"tools": {"verify":{"mode":"live","solution":"CodeNinja.slnx"}}` and restart to check a .NET solution in place. Use `"mode":"snapshot"` for a private copy of the inputs, with either a .NET `solution` or a [command recipe](docs/verification.md#command-recipes) for projects such as Python or Node.js. A recipe needs just a `build` or `test` command. For example, `"recipe":{"build":["npm","run","build"]}` uses automatic input and output discovery. Add `inputs`, `exclude` or `outputs` globs to customize it. The copy isn't a sandbox.

In edit mode, agents with `Verify` and shell access can share a build. Snapshot builds with artifacts reuse the room's last successful build when source, toolchain and artifact fingerprints match. Set `reuse: false` in a command recipe to disable this. Tests run serially and are never cached. Snapshot results identify the inputs tested and whether they still matched the checkout at the last check.

For legacy `.sln` files, enable every project in `Debug|Any CPU`. The [xUnit adapter](docs/verification.md#net-solutions) checks test results against the project's Debug DLL, including a literal `AssemblyName` override.

When a `verify` build failure notice mentions an agent, it notifies that agent automatically. Main doesn't need to repeat the mention.

### Sensitive files

Searches include ignored files by default (`search.respectIgnore: true` honors ignore rules). `Search`, `Grep`, `Glob`, `Symbols`, and the repository map hide common credential files and the contents of `.git`, `.claude`, `.codeninja`, `.ssh`, and `.aws` directories. `.env*` files are hidden except `.env.example`, `.env.sample`, and `.env.template`. See [the default patterns](settings.default.jsonc).

Add patterns via `{"search": {"sensitiveFiles": ["*.secret", "config/credentials/**"]}}`. Names match anywhere; patterns with `/` match paths relative to the project root. Lists combine across settings layers. This filter also excludes matching files from [undo checkpoints](docs/undo.md), but explicit `Read` and shell commands can still open them.

### Tool output truncation

`Grep` honors `respectIgnore: true` even for an explicit file or directory. It applies both `glob` and `type` when you supply both. Its `count` mode counts matching lines per file, except that a multiline search with a pattern that can span lines counts individual matches.

Results over `tools.maxResultChars` (default `10,000` UTF-16 code units) return an excerpt and a path in the [session folder](#logging). Excerpts stop short of splitting a surrogate pair and report the actual length shown. Shell and `Grep` cap at one million characters on disk. `Grep` counts context separators across batches but doesn't insert one before a binary-file notice. `Read` with `full: true` skips truncation up to `tools.read.maxFullChars` (default `100,000`), so use `offset` and `limit` for bigger files.

### Symbols and syntax feedback

`Symbols` outlines files and directories or finds definitions by exact name. `Search` matches the same names as well as file text. After a successful `Edit` or `Write`, CodeNinja reports syntax errors it finds on disk, without reverting the change. These checks use [Tree-sitter](docs/tree-sitter-grammars.md), not a compiler or language server.

The portable .NET tool and Native AOT builds bundle the same managed grammars: Bash, C (`.h` included), C++, C#, CSS, Go, HTML, JavaScript/JSX, JSON, Python (including `.pyi`), Razor, Rust, Swift, TOML and TypeScript/TSX (including `.mts` and `.cts`). Structural outlines include HTML IDs and plain headings, CSS selectors and keyframes, top-level JSON keys, and TOML tables and keys. [Swift and Razor support is partial](docs/tree-sitter-grammars.md#queries-and-caveats); valid code can trigger syntax warnings. `Search` also matches text in unsupported files.

### LSP

Install a [language server](docs/lsp.md) for definitions, references, and call hierarchies. CodeNinja has defaults for C#, Go, Python, Rust, and JS/TS. [Register other servers](docs/lsp.md#custom-servers) under `lsp.servers` by mapping file extensions to language IDs and specifying a command, arguments, and optional workspace root markers. [settings.default.jsonc](settings.default.jsonc) has 15 commented examples, including `clangd` and `sourcekit-lsp`.

Servers start on first use. CodeNinja rereads the requested file on every call, even if its size and modification time didn't change. A session shares up to eight processes across workspaces, retiring the least recently used idle server when it needs another slot. Raise `lsp.timeout` (default `60` s) if a large project times out loading. For C# startup problems check `csharp-ls --diagnose` first. CodeNinja handles unescaped file names in C# call hierarchy results, but `csharp-ls` 0.22.0 doesn't report outgoing calls.

### Adding and removing MCP servers

Run `codeninja mcp list` (or `/mcp list`), `add`, or `remove`, then restart. Project `.mcp.json` overrides settings. Set `"mcp": {"exposure":"discovery"}` and restart to expose `McpDiscover` and `McpCall` instead of sending every tool schema up front ([MCP guide](docs/mcp.md), [on-demand discovery](docs/mcp.md#on-demand-discovery)).

### Hook lists

Hooks run shell commands (`bash -c` in the project root, in parallel, 60 s default timeout) on session events. CodeNinja also imports hooks from user and project `.claude/settings.json` and project `.claude/settings.local.json` unless `claude.hooks` is `false`.

To run a script before Bash calls:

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

`matcher` is a case-insensitive regex against the full tool name, session source, or agent type. Omit it to match all.

#### Hook input and output

Each hook gets JSON on stdin with `hook_event_name`, `session_id`, `transcript_path`, `cwd`, `permission_mode` and the fields below.

| Event | Additional input | What a denial does |
|---|---|---|
| `SessionStart` | `source`: `startup`, `resume`, or `clear` | Ignored. |
| `UserPromptSubmit` | `prompt` | Stops the prompt before it reaches the model. |
| `PreToolUse` | `tool_name`, `tool_input` | Blocks the call (can't override mode restrictions). |
| `PostToolUse` | Tool name, input, `tool_response` | Adds a reason to the result; can't undo the call. |
| `Stop`, `SubagentStop` | `stop_hook_active` (children add agent details) | Continues the turn, up to `hooks.maxStopContinuations` (default `3`). |

Exit `2` with a reason on stderr to deny, or exit `0` and print only JSON like `{"decision":"deny","reason":"Run the tests first"}` (other exit codes and timeouts don't block). `deny` beats `ask`, which beats `allow`; `ask` doesn't prompt interactively and uses `hooks.askDefault` (default `allow`). Hooks can also return `additionalContext`, or `updatedInput` to replace tool arguments before CodeNinja re-checks and runs the tool.

## Skills

Save reusable instructions in `.agents/skills/<name>/SKILL.md` (the `name` must match the folder using lowercase letters, digits, and single hyphens), such as `.agents/skills/review-guide/SKILL.md`:

```markdown
---
name: review-guide
description: Check a change for missing tests
---
Read the diff. For each changed behavior, identify the test that covers it or describe the missing case.
```

Invoke it with `/review-guide` (with optional instructions) or let the model choose it. CodeNinja checks project `.agents/skills`, project `.claude/skills`, user `skills/`, and `~/.claude/skills` in order (first valid match wins; `claude.skills: false` skips Claude directories). Restart or resume after adding one.

## Delegating to a sub-agent

Ask CodeNinja to split independent work, like: `Have one agent review the API changes and another check test coverage. Compare their findings.` The `Agent` tool runs children in parallel; children can't delegate further. They start with fresh context unless you set `context: fork`, inherit or narrow the parent's mode, and can limit `Write`, `Edit`, and `Delete` to project-relative globs with `writeScope` (it doesn't restrict shell commands).

Define reusable types in `.agents/agents/reviewer.md`:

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

Types load from project `.agents/agents`, project `.claude/agents`, `~/.agents/agents`, and `~/.claude/agents` (`claude.agents: false` skips Claude directories; tool names are case-sensitive). A call's `model` overrides the type's profile; otherwise [Jev](#jev-decisions) can pick one, falling back to the parent's profile. Exclude providers or runners with `agents.routing.deniedProviders`.

### Asking questions

A CodeNinja child can call `RequestInput`. CodeNinja first tries to answer from main's history. If it needs you, it asks in a [question pane](#the-question-pane) or the connected [Herdr App panel](docs/herdr-app.md#answer-a-question). If neither is available, the child uses the recommended default or decides for itself.

### External runners: `claude`, `agy`, `codex` and `opencode`

Install and sign into the CLI on `PATH`, then set e.g. `runner: agy` on an agent type to use its models, tools, and credentials. Print runs must return a nonblank final answer; an empty result counts as a failure even after a successful exit. **In edit mode, external runners bypass approval prompts.** Ask and plan modes request the CLI's read-only or plan mode. CodeNinja's hooks and write checks don't run inside external CLIs, forks and edit-mode `writeScope` are rejected, and only `claude` accepts a type's `tools` list.

#### Harness profiles

The shipped `sub` profiles `claude`, `agy`, `codex`, and `opencode` let the agent pick an external CLI without a custom type (only `name`, `type`, `provider`, `model`, `effort`, `cost`, and `description` are allowed).

#### Forcing sub-agents onto a runner

A named entry in `agents.runners` overrides `*`. For example, to send reviewers to Agy and use CodeNinja for other types:

```json
{ "agents": { "runners": { "*": "codeninja", "reviewer": "agy" } } }
```

Switching runtimes drops the type's `model` and `effort`. Selecting a harness profile still launches its CLI even if the runner is `codeninja`.

#### Interactive Claude and Agy children

Start CodeNinja inside [Herdr Core](docs/herdr-app.md#interactive-claude-and-agy), [Herdr 1](docs/herdr.md#interactive-claude-and-agy) or tmux on macOS or Linux. Enable either runner independently. Core starts child terminals, while Herdr 1 and tmux open splits. For tmux, replace the `herdr` line with `"tmux": { "enabled": true },`.

```json
{
  "herdr": { "panes": true },
  "agents": {
    "agy": { "interactive": true, "idleMinutes": 30 },
    "claude": { "interactive": true, "idleMinutes": 30 }
  }
}
```

This changes how selected runners launch, not which runner is selected. Interactive children join chat and receive a roster even if chat is empty. You can type in the child's terminal or mention the child. After `idleMinutes` of inactivity (default 30), the terminal closes; a permitted mention wake can reopen the same conversation while the parent is live. Wakes wait for the input prompt and are refused if the child's original mode or directories are no longer permitted. Ctrl+C cancels startup or a wake.

Both runners default to print mode, also used for one-shot runs, Windows, or unavailable pane backends. The answer goes to the parent, not the chat. For interactive children, CodeNinja prefers Herdr 1 splits, then Core terminals, then tmux. Agy's launch status distinguishes `print · final answer only` from `interactive · chat joined`. Interactive Agy (tested with 1.6.4) loads relay hooks in a private `--add-dir` folder without changing your existing hooks. `codeninja-chat` is intercepted, not run as a shell command; `[codeninja-chat ok]` with `posted message #…` confirms a post despite the intentional denial. On [Herdr Core](docs/jev.md#herdr-core-and-startup-dialogs), answer dialogs in the child terminal named in the notice. Jev can answer supported startup dialogs only on Herdr 1 or tmux. See [interactive relay and wake details](docs/herdr.md#interactive-claude-and-agy).

## Session chat

Main and CodeNinja children share `ChatPost` and `ChatRead`. Set `mentions` to notify idle agents. Running agents receive messages with their next tool result or prompt. Once a child reads a peer's mention, unrelated unread posts won't trigger a second run. Follow-ups queued during a successful main wake run before the next prompt. In interactive sessions, mentioning `main` while it waits on a child can trigger a tool-free side reply. These attempts and wake runs share `chat.maxWakeRuns` (default `10`) per prompt or operator post. When the budget runs out, ordinary delivery continues. One-shot runs never wake main or start these side replies.

For delegated, implementation and review work, agents with chat tools receive instructions to report actionable findings, coordinate edits and record checks and gaps. Main checks open issues before reporting results. Reports are explicit posts, not automatic conclusions from a transcript. [Herdr App's Review tab](docs/herdr-app.md#use-the-panel) shows open and closed findings, active and recently released claims, verification reports and public build notices.

A `ChatPost` activity line shows the attempted call. Look for `posted message #…` to confirm that the chat stored it. `[no message]` marks a file action, not a post. Rejected calls show an error.

`chat.maxMessages` defaults to `0` (no limit on the number of messages). A positive value caps the session history, including `RequestInput` questions. If an older settings file specifies `500`, remove that entry or set it to `0` to lift the cap. `chat.maxMessageChars` (default `4000`) and `chat.maxDeliveryMessages` (default `20`) still limit individual posts and automatic deliveries.

- **Coordinate files:** `ChatPost {"file_action":"claim","path":"README.md"}` atomically claims one project-relative path. Only its owner can `release` it or `transfer` it with `"to":"agent-2"`. `ChatRead` previews up to 10 claims on the first page. Use `ChatRead {"claims_offset":0,"limit":50}` to page through claims by path without marking messages read. Claims are advisory, grant no permissions and expire when the live chat closes.
- **Track dependencies:** a child can send `ChatPost {"request":true,"text":"Please update README before the architecture test"}`. This mentions main and stays open across reads, resume and handoff. `ChatRead {"requests_only":true}` lists open requests. Main or the requester can close one with `ChatPost {"resolves":12,"text":"README updated"}`. Use `RequestInput` for a blocking decision instead.
- **Track findings:** use `ChatPost {"issue_action":"open","text":"Parser drops a trailing empty field; it misreads CSV rows ending in a comma."}`. The stored message ID is the issue ID. `ChatRead {"issues":"open"}` lists unresolved issues, including assigned and ready. Main assigns and closes; an assignee marks work ready with checks run or remaining gaps. See the [issue workflow](docs/architecture.md#session-chat-issues).
- **Record the result:** main can post `ChatPost {"integration":"passed","text":"Build clean; 230/230 tests passed"}`. Other results are `failed`, `partial` and `not_run`. Check open issues first: a passing check or integration report doesn't close them.

Native `Edit`, `Write` and `Delete` reject overlapping writes to the same target in the same CodeNinja process. If a peer changed a file, reread it in a separate round before `Write` or `Delete`, or use an exact-match `Edit`. `Edit` rejects ambiguous matches, even overlapping ones like `aa` in `aaa`. With `replace_all: true`, it replaces non-overlapping matches left to right. You don't need a claim for this check, and releasing a claim won't unblock an active write. Shell commands, external runners and manual editors don't participate.

The [chat log](docs/architecture.md#session-chat-records) also records each child run. For a new `Agent` call, `review_of` or `replaces` can name a prior agent (`agent-1` or `@agent-1`) without resuming or stopping it. Keep `.codeninja/chats/<sessionId>.jsonl` out of version control.

### Sub-agents in tmux panes

Start inside tmux 2.6+ with `tmux.enabled: true` for per-child panes plus chat and question panes in interactive sessions. In the chat pane, type `@agent-1 What did you find?` to reach a child, or `@main` (or no mention) for a tool-free side reply; use the main prompt to assign work.

`tmux.statusPane: true` independently adds a two-line session and context bar showing the profile, model and [reasoning effort](docs/model-profiles.md#customizing-profiles) for the next turn. In trusted Git working trees it also shows the branch or detached commit and a [change count](docs/security.md#passive-git-inspection). Staged and unstaged edits to the same file count once; untracked files count individually.

### The question pane

Enter an option number or type your own answer. After `agents.questions.timeoutMinutes` (default `7`), the child uses the recommendation or decides on its own (`agents.questions.maxPerWindow` defaults to `3` per prompt or chat post).

### Herdr

Start `codeninja` in a [Herdr](https://herdr.dev) terminal in a trusted project. CodeNinja reports working, idle and blocked states without a plugin. With `codeninja` on `PATH`, it can also register a resume command as soon as the first prompt is saved. `/clear` retires the previous session's command.

- **[Herdr 2 (App and Core)](docs/herdr-app.md):** Run `codeninja integration install herdr-app` once and put `hc` on `PATH`. With `"herdr": { "panes": true }`, Chat and status stay visible below the terminal. Chat shows message numbers, times, senders, mentions and coordination labels. Select text or copy a message without its labels. The single-line status bar shows session time, state, mode, turns, active agents, profile, model, effort, context usage and Git changes for the session's worktree. Use the Agents sidebar for children or enable **Sessions → Show agent tabs**. Questions open alongside Chat. The panel [shares private data and operator controls](docs/herdr-app.md#privacy-and-cleanup) locally. It lists recent sessions for projects with saved trust even after CodeNinja exits. Starting or resuming from **Sessions** opens a new tab. To reuse the current terminal, use `/clear` or `/resume` at the CodeNinja prompt. Esc cancels a confirmation or hides **Sessions**. [Customize the launcher](docs/herdr-app.md#customize-new-sessions) in Herdr's `programs.json`.
- **[Herdr 1 (TUI)](docs/herdr.md):** Set `"herdr": { "metadata": true, "panes": true }` for [sidebar tokens](docs/herdr.md#sidebar-and-metadata) and native chat, sub-agent and question splits on macOS and Linux. Neither tmux nor the desktop mod is needed.

`panes` and `metadata` are off by default. In Herdr App, `panel` follows `panes` unless set explicitly. Use `panel: false` to opt out of the panel and sidebar viewers, or `panel: true` with `panes: false` to open the panel manually. `herdr.core: false` disables Core; `herdr.enabled: false` disables both versions.

## Jev decisions

Jev is an optional TypeSafe service that ranks search results, picks sub-agent models and suggests skills. [Skill hints](docs/jev.md#skillhint) shorten descriptions and prompts to fit the request limit without cutting off skill names. It's off by default and can only be [enabled in your user settings](docs/jev.md#turning-jev-on-and-off). Review [what CodeNinja sends to TypeSafe](docs/jev.md) first, since payloads can include prompts, code snippets, paths, tool inputs, and questions.

## Logging

Sessions live under `~/.local/state/codeninja/sessions/` (or `$XDG_STATE_HOME/codeninja/sessions/`), grouped by project. Each session has a transcript (`<id>.jsonl`) and a diagnostics log (`<id>.log.jsonl`). Treat both files and saved tool outputs as private: they can contain prompts, code, and secrets. Saved tool output isn't deleted automatically.

The **session diagnostics log** is always on. Filter by `kind`: `settings-warning`, `baseline-warning`, `startupLoadFailed`, `startup-note`, `repoMapFailed`, `skill-warning`, `agent-warning`, `agent-resolution`, `agent-runner`, `agent-route`, `provider`, `cache`, `retry`, `recovery`, `loop`, `hook`, `mcp`, `jev`, `tmux`, `chat`, `herdr` and `question`, each described where its feature is logged in [DiagnosticEvents.cs](src/CodeNinja/Config/DiagnosticEvents.cs).

For one log across runs, set `logging.file` (absolute path or `~/...`) in user settings. `logging.logLevel.default` defaults to `Information`.

## Running the tests

Along with the [prerequisites](#prerequisites), install `jq`, Python 3.11+ with SQLite, and PowerShell 7.6+ (`pwsh`), then run from the repo root. Without `pwsh`, use `--no-tool` without `--aot` for a reduced run.

```bash
tests/run-all.sh
```

This builds with warnings as errors, runs the .NET and offline evaluation tests, installs the local package into `e2e-out/tools/`, and runs the harness self-tests (`--no-tool` skips packaging, `--aot` tests a native build, `--docker` builds the end-to-end image).

Use a temporary directory outside any Git checkout. The .NET tests set a private `HOME`; if you use rustup, put the installed toolchain on `PATH` first (`export PATH="$(dirname "$(rustup which rustc)"):$PATH"`) so the Rust language server can find Cargo. Inside Docker, run the suite as a non-root user with `docker run --init` so terminated child processes are reaped.

For standalone [outcome evaluations](tests/evals/README.md), run a Debug build and then `python3 -B tests/evals/run.py offline --out tests/evals/out/demo` for six paired tasks and JSON/Markdown reports.

Contributor guides: [Architecture](docs/architecture.md) | [End-to-end tests](tests/e2e/README.md) | [Model evaluation](docs/success-signal.md) | [Tree-sitter grammars](docs/tree-sitter-grammars.md) | [Publishing a release](docs/release.md)
