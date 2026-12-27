# LSP

The `LSP` tool gives the model type-aware code navigation using language servers you install: definitions, implementations, references, hover docs, file outlines, workspace symbols, and call hierarchy.

CodeNinja doesn't install or check for servers at startup. They start on demand; if one is missing, `LSP` returns an error saying what to install or configure.

`LSP` is read-only, so it works in `ask`, `plan`, and `edit` modes and sub-agents. It never edits files (no rename or code actions) and doesn't report diagnostics. Language servers aren't sandboxed in `ask` or `plan` mode: starting one can run project code (like `rust-analyzer` build scripts and proc macros, or `csharp-ls` MSBuild design-time builds), and project settings can point `lsp.servers.<id>.command` at any program.

## Installing servers

| Language (`<id>`) | Extensions | Default command | Install |
|---|---|---|---|
| C# (`csharp`) | `.cs` | `csharp-ls` | `dotnet tool install --global csharp-ls` |
| Go (`go`) | `.go` | `gopls` | `go install golang.org/x/tools/gopls@latest` |
| Python (`python`) | `.py`, `.pyi` | `pyright-langserver --stdio` | `npm install --global pyright` |
| Rust (`rust`) | `.rs` | `rust-analyzer` | `rustup component add rust-analyzer` (Cargo projects also need `cargo`) |
| TypeScript / JS (`typescript`) | `.ts`, `.mts`, `.cts`, `.tsx`, `.js`, `.mjs`, `.cjs`, `.jsx` | `tsc --lsp --stdio` | `npm install --global typescript` (TypeScript 7+) |

For C#, run `csharp-ls --diagnose` to check MSBuild discovery. A runtime alone isn't enough. If the server requires an older SDK than you have installed, install the matching SDK or test `DOTNET_ROLL_FORWARD=LatestMajor` in a temporary shell before starting CodeNinja. CodeNinja inherits that environment; it doesn't set a roll-forward policy. The Windows live test uses this workaround when no policy is set.

`tsc --lsp` requires TypeScript 7 or later. On TypeScript 6 or earlier, configure `typescript-language-server` instead:

```json
{
  "lsp": {
    "timeout": 60,
    "servers": {
      "typescript": {
        "command": "typescript-language-server",
        "args": ["--stdio"]
      }
    }
  }
}
```

## Settings

Configure `lsp.*` in any [settings file](../README.md#settings):

- `lsp.timeout` (default `60`): per-call timeout in seconds, covering startup, project loading, and the request. Also available in the REPL via [`/config`](../README.md#changing-settings-in-the-repl) (applies on the next start).
- `lsp.servers.<id>`: overrides a built-in server's `command` (required non-blank string) and optional `args` (string array, default empty). Bare commands resolve on `PATH`; commands with a directory separator resolve relative to the project root. Must be set in a settings file, not `/config`. Valid IDs (`csharp`, `go`, `python`, `rust`, `typescript`) are case-insensitive.

A higher settings layer replaces a language's entire entry without affecting other languages. Unknown keys, missing `command` values, or duplicate IDs in one file (even differing only in case) fail validation.

Custom languages aren't supported, and there is no per-server `env`, `initializationOptions`, or `${VAR}` expansion; servers run with CodeNinja's environment.

## Operations and output

`LSP` has the same nine operations as Claude Code's `LSP` tool:

| Operations | Required arguments |
|---|---|
| `goToDefinition`, `goToImplementation`, `findReferences`, `hover`, `prepareCallHierarchy`, `incomingCalls`, `outgoingCalls` | `file_path`, 1-based `line`, and either 1-based UTF-16 `character` or `symbol` |
| `documentSymbol` | `file_path` |
| `workspaceSymbol` | `file_path`, non-blank `query` |

`file_path` must be an absolute path to an existing supported file; its extension picks the server (even for `workspaceSymbol`). With `symbol`, CodeNinja uses the first whole-word match on `line`, or the first occurrence otherwise.

`hover` returns the server's hover text. Other operations use 1-based `<path>:<line>:<column>` locations, lowercase symbol kinds, and trimmed source lines (capped at 200 characters with `…`):

```text
findReferences, goToDefinition, goToImplementation:
/r/greet.go:4:6: func Greet(name string) string {
/r/main.go:6:14: fmt.Println(Greet("x"))

documentSymbol (inclusive line ranges, children indented two spaces):
/r/a.cs:3-46: class LanguageRegistry
  /r/a.cs:5-5: field _extensions

workspaceSymbol, prepareCallHierarchy:
/r/a.cs:3:21: class LanguageRegistry (in CodeNinja.CodeIntel)

incomingCalls:
/r/main.go:6:14: function main: fmt.Println(Greet("x"))

outgoingCalls:
/r/greet.go:4:6: function Greet
```

- `findReferences` includes the declaration.
- `incomingCalls` and `outgoingCalls` use the first `prepareCallHierarchy` item at that position. For C#, if a server returns the requested file's display URI with literal spaces or Unicode, CodeNinja sends the original escaped document URI on the follow-up. `csharp-ls` 0.22.0 returns no outgoing calls even when the code contains calls.
- Non-`file:` URIs (virtual or decompiled documents) show the URI and position without a source line.
- Output over 200 lines is truncated with `… <n> more`.
- Empty results return a plain line like `No references found at /r/x.go:4:6`.

## Lifecycle and file sync

Each server starts on the first call for its language, runs in the project root, and is shared by the session and its sub-agents. CodeNinja waits up to `lsp.timeout` for it to finish loading before sending requests. Ctrl+C cancels only the active request and leaves the server running; exiting CodeNinja shuts down all running servers.

Before each request, CodeNinja syncs disk edits (from CodeNinja or external tools) for tracked source files and common project files (`*.csproj`, `*.sln`, `*.slnx`, `Directory.Build.props`, `Directory.Packages.props`, `go.mod`, `go.sum`, `go.work`, `pyproject.toml`, `pyrightconfig.json`, `Cargo.toml`, `Cargo.lock`, `package.json`, `tsconfig.json`, `jsconfig.json`). Limits:

- Unlisted config files and unopened ignored files (like `.gitignore` entries) aren't synced.
- Detection uses file size and modification time, so an edit that leaves both unchanged can be missed.
- Reloading the project after a manifest file changes depends on the server.

## Errors

Failures return a single `error:` line:

| Error | Notes |
|---|---|
| `... was not found on PATH; install it or set lsp.servers.<id> in settings` | Install the server or set `lsp.servers.<id>`. |
| `... does not exist; fix lsp.servers.<id> in settings` | Fix the path in `lsp.servers.<id>`. |
| `... did not answer within 60 s` / `... is still loading the project (...)` | Raise `lsp.timeout` (especially for large projects on first load). The server stays running, so retrying often works. |
| `... could not start: ...` / `... failed to start: ...` / `... exited: ...` | Check the message or quoted stderr; the next call starts a fresh server. |
| `... does not support <operation>` | The server doesn't implement that operation. |
