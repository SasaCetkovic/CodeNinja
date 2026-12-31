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

- `lsp.timeout` (default `60`): per-call timeout in seconds, covering startup, file sync, project loading, and the request. Also available in the REPL via [`/config`](../README.md#changing-settings-in-the-repl) (applies on the next start).
- `lsp.servers.<id>`: adds a server or overrides a built-in (`csharp`, `go`, `python`, `rust`, `typescript`). Set this in a settings file, not `/config`. IDs are case-insensitive and can't be empty or contain whitespace. A higher settings layer replaces the entire entry for the same ID. Duplicate IDs in one file and unknown fields fail validation.

### Custom servers

[settings.default.jsonc](../settings.default.jsonc) includes 15 optional server examples in separate block comments. Install the executables you want, then copy the corresponding entries without the `/*` and `*/` delimiters. Don't leave a comma after the last entry. For example, to use `clangd` for C and C++:

```json
{
  "lsp": {
    "servers": {
      "clangd": {
        "command": "clangd",
        "args": ["--background-index"],
        "languageIds": { ".c": "c", ".h": "c", ".cpp": "cpp", ".hpp": "cpp" },
        "rootMarkers": ["compile_commands.json", "compile_flags.txt", ".clangd", ".git"]
      }
    }
  }
}
```

- `command` (required): the executable for a server that speaks LSP over stdio. Bare commands resolve on `PATH`. Relative command paths such as `./bin/my-ls` resolve from the CodeNinja project root, even for nested workspaces.
- `args` (optional): an array of strings, one per argument. Omitting it means no arguments, even when overriding a built-in command. A whole argument equal to `${serverTempDir}` requests a new temporary directory for this process. CodeNinja tries to remove it when the process stops. There is no environment variable expansion, per-server `env`, or `initializationOptions`. Servers inherit CodeNinja's environment.
- `languageIds` (required for new servers): map each extension, including the leading dot, to the language ID sent in `textDocument/didOpen`. Matching ignores case and uses only the last extension. Values keep their case. Explicit mappings add to or override built-in mappings; two servers can't explicitly claim the same extension. No Tree-sitter grammar is required.
- `rootMarkers` (optional): file or directory names, or suffix patterns like `*.xcodeproj`. The nearest directory containing any marker, starting at the source file's directory, becomes the server's workspace. Marker order doesn't matter. CodeNinja skips unreadable directories and stops at the project root. It uses the project root if no marker matches, markers are omitted, the file is outside the project, or its directory path passes through a symlink below the project root.

For multi-module builds, use markers that identify the whole build. A `CMakeLists.txt`, `pom.xml`, or `build.gradle` in every module can start a separate server for each module and limit cross-module navigation. The Java example uses `"args": ["-data", "${serverTempDir}"]` so JDTLS processes don't contend for Eclipse workspace locks, even with identical project names or concurrent sessions. This trades persistent indexes for isolation.

The SQL example uses `sqls` (`go install github.com/sqls-server/sqls@latest`). Local alias definitions don't need a database, but schema hover requires a configured connection. Use a current `yaml-language-server` for YAML; it can download schemas from SchemaStore. On Windows, supply the path to `R.exe` if it's not on `PATH`. JetBrains Kotlin LSP distributions may name the executable `intellij-server` instead of `kotlin-lsp`.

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

The first call starts a process for that server ID and workspace root. The session and its sub-agents share it across all extensions mapped to the server. The workspace root sets the working directory and LSP initialization paths. Without `rootMarkers`, this is the CodeNinja project root, including for all built-in defaults.

The session keeps at most eight servers across all IDs and roots. To make room it shuts down the least recently used idle server first. If all slots are busy or starting, retry later. Exiting CodeNinja shuts down all running servers, including those in nested workspaces.

Ctrl+C and timeouts normally cancel only the active request. If a message is already being written, CodeNinja allows up to 500 ms for it to finish. If the write stalls, CodeNinja closes the connection rather than risk sending another message after a partial one. Other requests sharing that server can fail; the next call starts a fresh process.

CodeNinja waits for reported LSP work progress and JDTLS project import (`language/status`) up to `lsp.timeout`. Servers that index silently or use other custom status messages can return incomplete results at first; retry after indexing. Navigation depends on capabilities advertised at initialization, not dynamically registered providers. Each process sees one fixed workspace folder. Requests for unavailable configuration sections return `null` per item so servers can use their defaults.

Before each request, CodeNinja syncs disk edits in the workspace for the server's own extensions and files matching its `rootMarkers`. Directory markers select roots; they don't subscribe to all the directory's contents. Each built-in also watches its own project files (for example, `*.csproj` for C#, `go.mod` for Go, `pyproject.toml` for Python, `Cargo.toml` for Rust, and `package.json` for JS/TS). Sync details:

- Unlisted config files and unopened ignored files (like `.gitignore` entries) aren't synced.
- Deleting a watched file that's open sends both a document close and a watched-file deletion.
- CodeNinja rereads `file_path` on every call. If it can't read the file, the call fails rather than using stale text. For other files, sync can miss edits that preserve both size and modification time.
- For an explicitly opened file symlink, CodeNinja tracks the final target's path, size, and modification time but keeps the link's URI.
- Reloading the project after a manifest file changes depends on the server.

## Errors

Failures return a single `error:` line:

| Error | Notes |
|---|---|
| `... was not found on PATH; install it or set lsp.servers.<id> in settings` | Install the server or set `lsp.servers.<id>`. |
| `... does not exist; fix lsp.servers.<id> in settings` | Fix the path in `lsp.servers.<id>`. |
| `... did not answer within 60 s` / `... is still loading the project (...)` | Raise `lsp.timeout` (especially for large projects on first load). A server that's still indexing normally stays running, so retrying often works. |
| `... could not start: ...` / `... failed to start: ...` / `... exited: ...` | Check the message or quoted stderr; the next call starts a fresh server. |
| `... failed <method>: ...` | The server returned an error for this request. A missing or nonnumeric JSON-RPC error code doesn't suppress the server's message. |
| `... does not support <operation>` | The server doesn't advertise that operation at initialization. |
| `language server limit (8) reached...` / `... is stopping; retry shortly` | Retry after another request or server shutdown finishes. |
