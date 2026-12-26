# Project trust and execution boundaries

**Trust enables repository code.** A trusted project can select a provider, inject instructions and run programs with the agent's privileges, even in ask mode. Use restricted startup for an unfamiliar checkout. If host access must be prevented, also use [Docker isolation](isolation.md); neither trust nor an editing mode is a sandbox.

## Opening a project

`codeninja` asks on a terminal before loading an unknown project. Press **Enter** to stay restricted, type **once** for trust during this run only, or **trust** to remember it. Other responses, including EOF, do not grant trust. Piped prompts, `-p`, JSONL, redirected output, help and configuration commands never ask. Without an explicit or saved grant, sessions start restricted. There is no project setting or trust environment variable.

```sh
codeninja trust status                 # or just: codeninja trust
codeninja --restricted -p 'Read src/main.cs and explain its entry point.'
codeninja --trust-project --mode ask  # one run; does not save a grant
codeninja trust grant                 # persist for this project
codeninja trust revoke                # forget before the next start
codeninja trust grant ../other        # one exact additional directory
codeninja --add-dir ../other          # requires trust for both roots
```

`trust status`, `grant` and `revoke` accept an optional directory. With no argument, the CLI starts at the working directory (or operator-provided `CODENINJA_PROJECT_ROOT`) and walks up to the nearest `.git` marker. Without one it uses the starting directory. This lookup runs no Git process and does not obey `core.worktree`, `GIT_DIR`, a remote URL, or a `.git` file pointing elsewhere. With an argument, trust management uses that exact directory instead of searching its parents. Review the printed physical path before granting trust.

Grants live under `$XDG_STATE_HOME/codeninja/trust` (default `~/.local/state/codeninja/trust`). Each file is named with the SHA-256 of the canonical absolute path and must contain that same path. Parent and leaf links are resolved; redirecting a link to another checkout does not transfer a grant. A missing, unreadable, malformed or linked grant is not authority. Grant files are atomically published with owner-only permissions on Unix. A grant directory inside the project is refused. Keep this user state private; do not check it in, share it between accounts, or let repositories manage it.

A grant trusts **a path, not a particular commit**. Changing branches, pulling new code, or replacing a directory at the same physical path does not require confirmation. Revoke before reusing a path for other content. Revocation does not kill a running session or undo a program that already ran. `--restricted` overrides even a saved grant without deleting it. It cannot be combined with a trust flag. Root trust flags apply to a session or `--list-profiles`, not subcommands. Placing them before a subcommand is an error. For Docker, use `isolated` first, then its own flags.

## What runs

The interactive banner and `/context` report project trust, the current mode and the actual isolation backend independently, for example `Project trust: restricted | Mode: ask | Isolation: local`. `--mode` defaults to ask for a new session and every one-shot, including one-shot resume. Interactive resume can restore a mode from its own session. Selecting edit does not turn on trust or Docker. Selecting trust does not turn on edit or Docker.

| Boundary | Restricted | Trusted |
| --- | --- | --- |
| Local CLI | User-selected model and local file tools. No project integrations or shell. Host account and networking remain available to the CLI. | Normal integrations and tools run with the host account's access. |
| [Docker worker](isolation.md) | Same restricted gates inside a disposable worker, no host profile or grant inheritance. | Programs, tools and children stay inside the worker. The project is mounted; outbound traffic is limited to the approved model gateway. |

`codeninja isolated --proxy-port 8080 --model local-coder` starts restricted, in ask mode. Build the trusted worker first, use a dedicated model gateway and review the [supported hosts, mount policy, failure and cleanup behavior](isolation.md). Isolation setup failure never triggers a local retry. The ordinary CLI does not implicitly opt into Docker.

[Harness presets](model-profiles.md#harness-presets) can further reduce the tools listed below. They cannot confer trust, increase permissions or start Docker implicitly. The shell-only `minimal` preset requires a verified Docker worker **and** project trust; a local project remains ineligible even with a saved grant. Selecting fewer tools is not OS confinement.

### Editor access

[`codeninja acp`](acp.md) binds local stdio to the operator's physical project root. Put policy flags **after** `acp`. There is no interactive trust prompt or wire-level grant. The editor cannot supply a profile, mode, executable, additional directory, hook override or MCP server. All attached sessions use the operator's launch mode (default ask), even on load. The client can read session history and submit prompts within those permissions; use only trusted editor configurations. Do not let a project choose launch arguments, working directory or environment. ACP does not support Docker and rejects isolation options.

### Input and launch inventory

| Source / launch path | Restricted policy |
| --- | --- |
| Argument parser, root discovery, settings | No `@response-file` expansion. Resolve trust before user seeding, merging, profile expansion, logging configuration or probes. Ignore `.codeninja/settings[.local].json[c]`, `.claude/settings[.local].json` and `.mcp.json` entirely, even if malformed. User settings, CLI overrides, user profile credentials and the normal model connection still apply. The optional operator file log is disabled. |
| System prompt and discovery | Use shipped or user prompt variants only. No project `.codeninja/prompts`, `AGENTS.md`, `CLAUDE.md`, Claude home instructions, agent definitions, skills, skill hints, repository map, startup indexing or background file suggestions. Profile switches and deferred resume use the same policy. |
| Hooks and connections | Disable hooks (including user and Claude imports), MCP stdio/HTTP, Jev decisions, language servers, tmux panes, Herdr reporting, external editors and Claude relay startup. Even user-defined commands can consult local files or resolve a program from the checkout. |
| Tools and children | Advertise only `Read`, `Edit`, `Write` and `Delete`. No shell, external search, skill, MCP, LSP, chat, agent delegation or external runners. No prerequisite process probes. File paths must be absolute and under the primary root, without symbolic links or reparse points. Ask denies writes; plan limits writes to `.agents/plans/**`; edit enables file changes. Supply paths to inspect; there is no automatic project summary. |
| Session input | Separate session and log directories (the normal project key with `.restricted` appended); no replay across trust levels, including legacy trusted sessions. No project chat/inbox, handoff scan, automatic handoff, `/handoff`, `/diff` or passive Git snapshot. Stored permissions cannot supply trust. |
| Configuration inspection | `--help`, `profiles list`, `--list-profiles`, `prompt list/show` and `mcp list` do not start a session, tools or integrations. Unknown roots see user/shipped configuration. `--trust-project --list-profiles` includes the project for one listing. Project MCP edits and `prompt edit` need saved trust; restricted `/config` and `/mcp` operate on user settings only, not a way to activate a project. Changes to disabled integrations do not enable them in this session. |
| Other CLI commands | `login`/`logout` are explicit operator actions on user credentials, not project startup. Internal pane/relay commands are explicit IPC entry points, not project-selected launchers. Never run commands suggested by an unreviewed checkout merely to inspect it. |

`--add-dir` and `/add-dir` require a trusted primary session and a **separate saved grant** for each additional directory. The primary grant never authorizes other instructions, write roots or external runner directories. CodeNinja resolves added directories to physical paths before showing them to the model, granting write scope or saving them. Before replay, resume checks directory history, including directories removed after instructions could have entered the transcript. A missing grant or a saved path redirected through a link blocks that resume. Start a fresh session if the path changed. Trusting an additional directory does not merge its settings into the primary project.

`--worktree NAME` runs Git to create/use a linked checkout. It requires trust for the source before invoking Git, then trust for the exact target before opening or creating it. Use `--trust-worktree` for the named target for that run, or grant an existing target separately. For example `codeninja --trust-project --worktree docs --trust-worktree` explicitly authorizes both. A normal invocation from inside the linked checkout resolves its own trust and history, never those of the common Git directory. Trust flags must be repeated on later runs if no grant was saved.

### Passive Git inspection

Trusted `/diff`, change summaries and child status inspect the working tree with a temporary, config-free Git directory and private index. The repository object store is an alternate for reads; baseline objects live with the session. Git metadata probes disable hooks, fsmonitor, lazy network fetches and optional locks. File inspection does not inherit system, global, repository or environment Git configuration. No configured clean/process filters, external diff or textconv drivers run. Private status reconstructs only HEAD. This view may differ from normal Git, especially with LFS, custom excludes, line endings, submodules, split indexes or partial clones. A failed view does not fall back to unprotected Git inspection. Explicit Git operations such as trusted worktree checkout/removal and operator/model shell commands are **not** passive inspections; review hooks and filters before enabling them.

## Migration and limits

- CI relying on repository settings, skills, hooks, `rg`, delegation or shell tools must opt into `--trust-project` on every reviewed run or provision a private grant. Do not blanket-trust forks or unreviewed PRs. Piped prompts are never used as trust answers. Programs that used command-line `@files` must pass arguments explicitly.
- Move approved profiles to your private user settings for restricted operation. A missing user profile/credential is an error, not a reason to read the project's version. After trust changes a resume ID may not be found; use the original trust level only after reviewing the project again. Existing project directories now use physical session keys even outside Git. Older histories recorded under a directory alias may no longer be found. The old history is not deleted or migrated.
- Local protection assumes a trusted CLI/runtime, environment, user directories (including settings, prompts, credentials, temporary files and state), terminal and stable filesystem. Keep them outside checkouts. Restricted startup refuses overlapping user storage. **Local checks are not OS confinement**: hard links, bind mounts, special files, concurrent filesystem changes, a compromised toolchain or same-user processes are outside this guarantee. Use a disposable VM or the documented container boundary for hostile input. Do not open your home directory as an unfamiliar project.
- A model can still see the project path, the prompt and requested file contents, and can be misled by those contents. Restricted mode does not redact individual files or make model access offline. Protect secrets and review edits before running generated code, activating configuration or granting trust. Trusted local integrations are not constrained by ask/plan/edit permissions on model tools.

## Verification

`dotnet test CodeNinja.slnx --filter 'FullyQualifiedName~ProjectTrustTests|FullyQualifiedName~WorkingTreeSnapshotsTests|FullyQualifiedName~CommandLineWorktreeTests|FullyQualifiedName~CommandLineAddDirTests'` uses isolated homes, recording providers, local markers and temporary repositories. `tests/run-all.sh` also exercises trusted workflows with a fake provider. Run `python3 -B tests/isolation/run.py` separately for the [real Docker boundary](isolation.md#verification); it needs Docker, not live model credentials.
