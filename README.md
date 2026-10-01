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

## Delegating to a fresh sub-agent

The model can call `Agent` to delegate an independent task. Supply `description` (a short status label) and `prompt` (the complete task); the child receives no parent conversation history. It uses the same turn loop and tools, project/user instructions, frozen skill catalog and repository map, with a git status snapshot in its task. Its final assistant text becomes the parent tool result and follows the normal output truncation and spill rules.

Optional arguments:

- `context`: omit it or use `"fresh"`. Forked context is unsupported and returns an error.
- `model`: a configured profile name. Unknown names return an error; the parent profile stays unchanged.
- `writeScope`: an array of project-relative globs, such as `["src/**", ".agents/plans/review.md"]`. Writes must satisfy the child and parent scopes, including in plan mode. An empty array permits no path-based writes.
- `subagent_type`: reserved; a nonempty value returns an error.

Children inherit the parent's ask, plan or edit mode and cannot spawn further children. All tool schemas remain visible; the gate blocks recursive delegation. Path scopes apply to write tools and are workflow restrictions; shell commands are not confined by them. Child tasks do not run `UserPromptSubmit` or `Stop` hooks; tool hooks still run.

Start, tool count and completion status go to stderr. Child answers and reasoning are kept out of the terminal, and one-shot stdout contains the root answer. Root cancellation stops children. Child transcripts are stored beside the parent as `<parentId>.<n>.jsonl`, with parent and spawn-call metadata; numbering continues after existing children when the parent resumes. Children are not resumed automatically.
