# Project trust and execution boundaries

**Trusting a project lets it run code.** A trusted project can pick a provider, inject instructions, and run programs with the agent's privileges, even in ask mode. Start restricted in unfamiliar checkouts. To block host access, also use [Docker isolation](isolation.md); neither trust nor an editing mode is a sandbox.

## Opening a project

In a terminal, `codeninja` asks before loading an unknown project: **Enter** stays restricted, **once** trusts this run only, and **trust** saves it. Anything else, including EOF, stays restricted. Piped prompts, `-p`, JSONL, help, configuration commands and sessions with stdin, stdout or stderr redirected never prompt or read trust answers. Without an explicit or saved grant, sessions start restricted. No project setting or environment variable grants trust.

```sh
codeninja trust status                 # or just: codeninja trust
codeninja --restricted -p 'Read src/main.cs and explain its entry point.'
codeninja --trust-project --mode ask   # one run; does not save a grant
codeninja trust grant                  # save for this project
codeninja trust revoke                 # forget before the next start
codeninja trust grant ../other         # one exact additional directory
codeninja --add-dir ../other           # requires trust for both roots
```

`trust status`, `grant`, and `revoke` take an optional directory. Without one, `codeninja` walks up from the working directory (or `CODENINJA_PROJECT_ROOT`) to the nearest `.git` marker, or uses the starting directory. This lookup never runs Git and ignores `core.worktree`, `GIT_DIR`, remote URLs, and `.git` files pointing elsewhere. Passing a directory targets that exact path without searching parents. Check the printed physical path before granting trust.

Grants live under `$XDG_STATE_HOME/codeninja/trust` (default `~/.local/state/codeninja/trust`). Each grant is bound to the project's canonical path, with parent and leaf links resolved so redirecting a link to another checkout never transfers trust. Grant, lookup and revocation use the filesystem's spelling of the physical path, not a lowercased key. Different names remain distinct on case-sensitive volumes. Legacy grants under other spellings aren't migrated; inspect `trust status` and grant again only after review. Missing, unreadable, malformed or symlinked grant files are ignored, and grant directories inside a project are refused. On Unix, grant files use owner-only permissions. Keep this directory private: do not check it in, share it between accounts, or let repositories manage it.

A grant trusts **a path, not a commit**. Switching branches, pulling new code, or replacing the directory at that physical path will not re-prompt. Revoke trust before reusing a path for different content. Revocation does not stop a running session or undo programs that already ran. `--restricted` overrides a saved grant without deleting it and cannot be combined with a trust flag. Top-level trust flags apply only to a session or `--list-profiles` and fail before subcommands. For Docker, put `isolated` first, then its flags.

## What runs

The interactive banner and `/context` show project trust, mode, and isolation independently, for example `Project trust: restricted | Mode: ask | Isolation: local`. `--mode` defaults to ask for new sessions and all one-shot runs, including one-shot resume. Interactive resume can restore its own saved mode. Trust, mode, and Docker are independent: edit does not enable trust or Docker, and trust does not enable edit or Docker.

| Boundary | Restricted | Trusted |
| --- | --- | --- |
| Local CLI | Your chosen model and local file tools only; no project integrations or shell. The CLI keeps host account and network access. | Normal tools and integrations run with your host account's access. |
| [Docker worker](isolation.md) | Same restrictions in a disposable worker; inherits no host profiles or grants. | Programs, tools, and child processes stay in the worker. The project is mounted; outbound traffic goes only to the approved model gateway. |

`codeninja isolated --proxy-port 8080 --model local-coder` starts restricted in ask mode. Build the trusted worker first, use a dedicated model gateway, and review the [supported hosts, mount policy, failure and cleanup behavior](isolation.md). Failed isolation setup never falls back locally, and the normal CLI never enables Docker automatically.

[Harness presets](model-profiles.md#harness-presets) can cut tools further, but never grant trust, raise permissions, or start Docker. The shell-only `minimal` preset requires a verified Docker worker **and** project trust; local projects cannot use it even with a saved grant. Fewer tools are not OS confinement.

`--system-prompt <text>` replaces the entire stable system message for a one-shot run, including any restricted-project reminder. It neither grants trust nor changes tools, mode, or isolation. It doesn't disable trusted project hooks or providers, erase conversation history, or prevent turn context from reaching the model. The CLI saves prefix hashes rather than the override text. Don't put secrets in it: shell history and process arguments can expose it, and the model can repeat it in saved output.

### Editor access

[`codeninja acp`](acp.md) binds local stdio to your physical project root, with no trust prompt or wire-level grant. Put policy flags **after** `acp`. The editor cannot pass a profile, mode, executable, additional directory, hook override, or MCP server, and loaded sessions still use your launch mode (default ask). Because the client can read session history and send prompts within those permissions, use only trusted editor configs and never let a project set launch arguments, working directory, or environment. ACP does not support Docker and rejects isolation options.

### Herdr App access

`codeninja integration install herdr-app` adds a launcher and mod to your Herdr App home. It doesn't grant project trust. In a trusted interactive Core session, `herdr.panes: true` enables the installed [live panel](herdr-app.md#privacy-and-cleanup) in the running App and opens read-only child output viewers in Core. `herdr.panel: true` enables the live panel independently of panes. Both settings can publish private session data to local files even after the panel is closed. Set `herdr.panel: false` to opt out of automatic panel data and child output viewers. A process with access to those files can read chat and questions, post as the operator and answer pending child questions. Mentions can wake agents with their existing permissions. Keep the app home outside checkouts and shared folders, and use only trusted mods.

### Input and launch inventory

| Source / launch path | Restricted policy |
| --- | --- |
| Argument parser, root discovery, settings | No `@response-file` expansion. Trust resolves before loading settings, profiles, logs, or probes. Ignores `.codeninja/settings[.local].json[c]`, `.claude/settings[.local].json`, and `.mcp.json` even if malformed. User settings, CLI overrides, user profile credentials, and the normal model connection still apply; the optional operator file log is disabled. |
| System prompt and discovery | Shipped or user prompt variants only. Skips project `.codeninja/prompts`, `AGENTS.md`, `CLAUDE.md`, Claude home instructions, agent definitions, skills, skill hints, repository map, startup indexing, and background file suggestions. Same policy on profile switches and deferred resume. |
| Hooks and connections | Disables hooks (including user and Claude imports), MCP stdio/HTTP, Jev decisions, language servers, tmux panes, [Herdr 1 reporting and panes](herdr.md), [Herdr Core reports, child terminals and the App panel](herdr-app.md), external editors, and interactive relay startup for Claude and Agy. Even user-defined commands stay off because they can read local files or resolve a program from the checkout. |
| Tools and children | Only `Read`, `Edit`, `Write`, and `Delete`. No shell, external search, skills, MCP, LSP, chat, agent delegation, external runners, or prerequisite process probes. Paths must be absolute and inside the primary root, with no symlinks or reparse points. Ask blocks writes; plan limits writes to `.agents/plans/**`; edit allows changes. Supply paths to inspect; there is no automatic project summary. |
| Session input | Separate session and log directories (`.restricted` appended to the project key); no replay across trust levels, including legacy trusted sessions. No project chat/inbox, handoff scan, automatic handoff, `/handoff`, `/diff`, or passive Git snapshot. Stored permissions never grant trust. |
| Configuration inspection | `--help`, `profiles list`, `--list-profiles`, `prompt list/show`, and `mcp list` never start sessions, tools, or integrations; unknown roots see only user and shipped config. `--trust-project --list-profiles` includes the project once. Project MCP edits and `prompt edit` need saved trust. Restricted `/config` and `/mcp` edit user settings only and cannot activate a project; editing disabled integrations does not enable them in the current session. |
| Other CLI commands | `login`/`logout` manage user credentials, not project startup. Internal pane/relay commands are explicit IPC entry points, not project-selected launchers. Never run commands suggested by an unreviewed checkout just to inspect it. |

`--add-dir` and `/add-dir` require a trusted primary session and a **separate saved grant** for each additional directory. The primary grant never authorizes other instructions, write roots, or external runner directories. Added directories resolve to physical paths before being shown to the model, given write scope, or saved. Resume rechecks every directory from session history, including ones removed after instructions could have entered the transcript. A missing grant or redirected link blocks resume; start a fresh session if the path changed. Trusting an additional directory never merges its settings into the primary project.

`--worktree NAME` runs Git to create or open a linked checkout. It requires trust for the source before running Git, and trust for the exact target before creating or opening it. Pass `--trust-worktree` for that run (for example `codeninja --trust-project --worktree docs --trust-worktree`) or grant an existing target separately. Running inside a linked checkout uses that worktree's own trust and history, never the common Git directory's. Without a saved grant, repeat trust flags on later runs.

### Passive Git inspection

Trusted `/diff`, change summaries, child status, and the tmux status pane inspect the working tree using a temporary Git directory and private index, ignoring system, global, repository and environment Git config as well as implicit user ignore and attributes files. Configured clean/process filters, external diff, and textconv drivers do not run, and Git metadata probes disable hooks, fsmonitor, lazy network fetches, and optional locks. Because this view reconstructs only HEAD, it can differ from normal Git with LFS, custom excludes, line endings, submodules, split indexes, or partial clones. Failures never fall back to unprotected Git. For example, a CRLF checkout of LF files under `core.autocrlf=true` can look modified to passive Git. CodeNinja then retains the worktree rather than risk deleting edits. On Windows, passive commands enable `core.longpaths` for that invocation so Git can write long loose-object paths. Git can still reject a long worktree or object directory during startup, before it applies the option. Explicit Git operations such as trusted worktree checkout/removal and operator or model shell commands are **not** passive; review hooks and filters before enabling them.

The status pane shows the branch (including before the first commit) or `detached@<short-id>` and the number of Git status entries. A file with both staged and unstaged edits counts once, as does a staged rename. Untracked files count individually. The pane pins Git probes to the project’s own `.git` directory or worktree file. It refreshes in the background on open, after turns, and periodically. It omits both fields outside a working tree or if inspection fails, exceeds the five-second deadline or output limits, or needs to copy an index larger than 16 MiB. Failed probes wait for the next periodic refresh. The pane never sends paths or status output to the model.

## Migration and limits

- CI jobs needing repository settings, skills, hooks, `rg`, delegation, or shell tools must pass `--trust-project` on every reviewed run or provision a private grant. Do not blanket-trust forks or unreviewed PRs. Commands that used `@files` must pass arguments directly.
- Move approved profiles to your private user settings for restricted runs. A missing user profile or credential fails instead of reading the project's version. After trust changes, a resume ID may not be found; use the original trust level only after reviewing the project again. Projects now use physical session keys even outside Git, so older histories under a directory alias may not appear (they are not deleted or migrated).
- [Resuming after a move](session-recovery.md#resume-after-moving-a-project) requires an explicit old root and ID. `--moved-from` authorizes copying that conversation into the current project, **not** trusting either path. Review the destination first: its provider can receive the old transcript, including instructions and tool results. The destination's trust level selects both session stores; there is no fallback. Review and revoke any old grant before reusing its path.
- Local protection assumes a trusted CLI/runtime, environment, terminal, stable filesystem, and user storage (settings, prompts, credentials, temp files, and state) kept outside checkouts. Restricted startup refuses overlapping user storage. **Local checks are not OS confinement**: hard links, bind mounts, special files, concurrent filesystem changes, a compromised toolchain, and same-user processes fall outside this guarantee. For hostile input, use a disposable VM or the documented container boundary. Do not open your home directory as an unfamiliar project.
- The model still sees the project path, prompt, and requested files, and file contents can mislead it. Restricted mode does not redact files or make model access offline. Protect secrets and review edits before running generated code, activating config, or granting trust. Ask, plan, and edit permissions on model tools do not constrain trusted local integrations.

## Verification

`dotnet test CodeNinja.slnx --filter 'FullyQualifiedName~ProjectTrustTests|FullyQualifiedName~WorkingTreeSnapshotsTests|FullyQualifiedName~CommandLineWorktreeTests|FullyQualifiedName~CommandLineAddDirTests'` runs locally with isolated state and recording providers. `tests/run-all.sh` also tests trusted workflows with a fake provider. Run `python3 -B tests/isolation/run.py` separately for the [real Docker boundary](isolation.md#verification); it needs Docker, not live model credentials.
