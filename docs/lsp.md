# LSP

The `LSP` tool gives the model type-aware code navigation through language servers you install: go to definition or implementation, find references, hover docs, file outlines, workspace symbol search, and call hierarchy.

CodeNinja does not install or check for language servers at startup. Install the servers you want, and they start on demand. If a server is missing when the model calls `LSP`, it gets an error explaining what to install or configure.

`LSP` is read-only, so it works in `ask`, `plan`, and `edit` modes and in sub-agents. It never edits files (no rename or code actions, and `workspace/applyEdit` is refused) and does not report diagnostics. Keep in mind that `ask` and `plan` modes do not sandbox language servers: starting one can execute project code (such as `rust-analyzer` build scripts and proc macros, or `csharp-ls` MSBuild design-time builds), and project settings can point `lsp.servers.<id>.command` at any program.

## Installing servers

| Language (key) | Extensions | Default command | Install |
|---|---|---|---|
| C# (`csharp`) | `.cs` | `csharp-ls` | `dotnet tool install --global csharp-ls` |
| Go (`go`) | `.go` | `gopls` | `go install golang.org/x/tools/gopls@latest` |
| Python (`python`) | `.py`, `.pyi` | `pyright-langserver --stdio` | `npm install --global pyright` |
| Rust (`rust`) | `.rs` | `rust-analyzer` | `rustup component add rust-analyzer` (Cargo projects also need `cargo`) |
| TypeScript / JS (`typescript`) | `.ts`, `.mts`, `.cts`, `.tsx`, `.js`, `.mjs`, `.cjs`, `.jsx` | `tsc --lsp --stdio` | `npm install --global typescript` (TypeScript 7+) |

The key in parentheses is the server `<id>` used in settings. Bare commands are resolved on `PATH`; commands with a directory separator are treated as paths relative to the project root.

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

Configure `lsp.*` in any [settings file](../README.md#settings).

`lsp.timeout` (default `60`) sets the per-call timeout in seconds, covering server startup, project loading, and the request itself. You can also set it in the REPL with [`/config`](../README.md#changing-settings-in-the-repl); the new value applies on the next start.

`lsp.servers.<id>` overrides a built-in server's `command` (required non-blank string) and optional `args` (string array, default empty). Valid keys are `csharp`, `go`, `python`, `rust`, and `typescript`, matched case-insensitively. Set it in a settings file (`lsp.servers` is not available in `/config`).

A higher settings layer replaces that language's entire entry and leaves other languages untouched. Unknown keys, missing `command` values, or duplicate IDs in one file (even differing only in case) fail settings validation.

Only the five built-in languages are supported; you cannot register custom languages. There are also no per-server `env` or `initializationOptions` settings and no `${VAR}` expansion, so servers run with CodeNinja's environment.

## Operations and output

`LSP` provides the same nine operations as Claude Code's `LSP` tool:

| Operations | Required arguments |
|---|---|
| `goToDefinition`, `goToImplementation`, `findReferences`, `hover`, `prepareCallHierarchy`, `incomingCalls`, `outgoingCalls` | `file_path`, 1-based `line`, and either 1-based UTF-16 `character` or `symbol` |
| `documentSymbol` | `file_path` |
| `workspaceSymbol` | `file_path`, non-blank `query` |

`file_path` must be an absolute path to an existing supported file; its extension selects the language server (including for `workspaceSymbol`). With `symbol`, CodeNinja uses the first whole-word match on `line`, or the first occurrence otherwise.

`hover` returns the server's hover text. Other operations format locations as 1-based `<path>:<line>:<column>` with the source line appended (trimmed and cut at 200 characters with `…`) and lowercase symbol kinds:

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
- `incomingCalls` and `outgoingCalls` use the first item returned by `prepareCallHierarchy` at that position.
- Non-`file:` URIs (such as virtual or decompiled documents) show the URI and position with no source line.
- Output over 200 lines is truncated to 200 lines followed by `… <n> more`.
- Empty results return a plain line such as `No references found at /r/x.go:4:6`.

## Lifecycle and file sync

A server starts on the first call for its language, runs in the project root, and is shared by the session and its sub-agents. CodeNinja waits for the server to finish loading before sending requests (within `lsp.timeout`). Pressing Ctrl+C cancels only the active request and leaves the server running; exiting CodeNinja shuts down every running server.

Before each request, CodeNinja syncs disk changes to the server for tracked source files and common project files (`*.csproj`, `*.sln`, `*.slnx`, `Directory.Build.props`, `Directory.Packages.props`, `go.mod`, `go.sum`, `go.work`, `pyproject.toml`, `pyrightconfig.json`, `Cargo.toml`, `Cargo.lock`, `package.json`, `tsconfig.json`, `jsconfig.json`). Edits made by CodeNinja or external tools are picked up without a file watcher, with a few limits:

- Ignored files (such as `.gitignore` entries) that are not already open and unlisted config files are not reported.
- Changes are detected by file size and modification time, so an edit that keeps both unchanged can be missed.
- Whether a server reloads its project after a manifest file changes depends on the server.

## Errors

Every failure returns a single `error:` line. Common errors and how to handle them:

| Error | What to do |
|---|---|
| `... was not found on PATH; install it or set lsp.servers.<id> in settings` | Install the server or configure its command under `lsp.servers.<id>`. |
| `... does not exist; fix lsp.servers.<id> in settings` | Fix the configured path in your settings file. |
| `... did not answer within 60 s` / `... is still loading the project (...)` | Raise `lsp.timeout` (especially for large projects on first load). The server keeps running after a timeout, so retrying often works. |
| `... could not start: ...` / `... failed to start: ...` / `... exited: ...` | Check the error message or quoted stderr. The next call automatically starts a fresh server. |
| `... does not support <operation>` | The installed server does not implement that LSP capability. |
