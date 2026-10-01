# CodeNinja

CodeNinja is a CLI coding agent built for .NET 10.

## Prerequisites

- .NET 10 runtime / SDK
- Linux or macOS (Windows supported via WSL)
- ripgrep (`rg`) >= 15
- `git`
- `bash`

## Installation

Install as a global .NET tool:

```bash
dotnet tool install -g codeninja
```

Or install from a local package source:

```bash
dotnet tool install -g codeninja --add-source ./nupkg
```

## Usage

Check version:

```bash
codeninja --version
```

## Delegating to a sub-agent

The model can call `Agent` to delegate a task. Supply `description` (a short status label) and `prompt` (the complete task). By default, a fresh child receives no parent conversation history. It uses the same turn loop and tools, project/user instructions, frozen skill catalog and repository map, with a git status snapshot in its task. Its final assistant text becomes the parent tool result and follows the normal output truncation and spill rules.

Optional arguments:

- `context`: omit it or use `"fresh"` for independent history, or use `"fork"` to inherit all committed parent history, including tool exchanges, activated skills and the current user message. The entire assistant unit spawning the children is excluded, including its text, calls and results. Forks retain the exact parent stable prefix, tool schemas and edit format even when a different model profile is selected. Copied readable reasoning is removed when the model or protocol differs; protected reasoning is also removed when the provider differs. The parent history remains unchanged.
- `model`: a configured profile name. Unknown names return an error; the parent profile stays unchanged.
- `writeScope`: an array of project-relative globs, such as `["src/**", ".agents/plans/review.md"]`. Writes must satisfy the child and parent scopes, including in plan mode. An empty array permits no path-based writes.
- `subagent_type`: reserved; a nonempty value returns an error.

Children inherit the parent's ask, plan or edit mode and cannot spawn further children. All tool schemas remain visible; the gate blocks recursive delegation. Path scopes apply to write tools and are workflow restrictions; shell commands are not confined by them. Child tasks do not run `UserPromptSubmit` or `Stop` hooks; tool hooks still run.

Fork tasks announce the effective mode and the intersection of child, inherited and mode write scopes. Inherited exchanges are persisted before the child task in its own transcript; sibling forks share the same inherited history and keep their tasks and results isolated.

Several `Agent` calls in one assistant batch run concurrently, alongside the parent's ordinary tools. Delegation bypasses the parent's write/exec sequencer. Each child owns an independent sequencer that runs its ordinary write/exec calls in batch order, so a waiting parent or sibling does not hold up another child's scoped writes. `Write` and `Edit` must satisfy both parent and child scopes.

Start, tool count and completion status go to stderr. Child answers and reasoning are kept out of the terminal, and one-shot stdout contains the root answer. Ctrl+C cancels every active child, including queued tools, and each cancelled `Agent` call returns `error: cancelled`. Child transcripts are stored beside the parent as `<parentId>.<n>.jsonl`, with parent and spawn-call metadata; an atomic counter starts above the highest existing numeric child suffix when the parent resumes, and occupied filenames are never overwritten. Children are not resumed automatically.
