# LSP

The `LSP` tool gives the model type-aware code navigation through language servers you install: go to a definition or an implementation, find references, read hover text, outline a file, search the project's symbols, and walk the call hierarchy. It covers the languages CodeNinja already parses: C#, Go, Python, Rust, TypeScript/TSX and JavaScript/JSX. The name, the nine operations and their meaning follow Claude Code's `LSP` tool. CodeNinja never downloads, installs or version-checks a server, and no server is a startup prerequisite: the tool is always in the tool list, and a call for a language whose server is missing returns an `error:` line that says how to fix it.

`LSP` is a read tool, so it runs in ask, plan and edit modes and in sub-agents. It never edits: there is no rename or code action, a server's `workspace/applyEdit` request is refused, and it reports no diagnostics, neither as an operation nor after edits. Read access is not a sandbox, though (modes are a workflow guard, NFR7): starting a server can run project code, such as rust-analyzer's build scripts and proc macros or csharp-ls's MSBuild design-time builds, and a project's settings can set `lsp.servers.<id>.command` to any program.

## Servers

| Language | Files (`languageId`) | Project files | Default command | Install |
|---|---|---|---|---|
| C# (`csharp`) | `.cs` (`csharp`) | `*.csproj`, `*.sln`, `*.slnx`, `Directory.Build.props`, `Directory.Packages.props` | `csharp-ls` | `dotnet tool install --global csharp-ls` |
| Go (`go`) | `.go` (`go`) | `go.mod`, `go.sum`, `go.work` | `gopls` | `go install golang.org/x/tools/gopls@latest` |
| Python (`python`) | `.py`, `.pyi` (`python`) | `pyproject.toml`, `pyrightconfig.json` | `pyright-langserver --stdio` | `npm install --global pyright` |
| Rust (`rust`) | `.rs` (`rust`) | `Cargo.toml`, `Cargo.lock` | `rust-analyzer` | `rustup component add rust-analyzer`; a Cargo project also needs `cargo` |
| TypeScript (`typescript`) | `.ts`, `.mts`, `.cts` (`typescript`), `.tsx` (`typescriptreact`), `.js`, `.mjs`, `.cjs` (`javascript`), `.jsx` (`javascriptreact`) | `package.json`, `tsconfig.json`, `jsconfig.json` | `tsc --lsp --stdio` | `npm install --global typescript` (TypeScript 7 or later) |

The id in parentheses is the server's key in `lsp.servers`. The project files are the ones whose changes the tool reports to the server (see [Readiness and sync](#readiness-and-sync)). A bare command is looked up on `PATH` (on Windows only with each `PATHEXT` extension appended, as `cmd.exe` does, so npm's extensionless shell shim beside `tsc.cmd` is skipped, and a `.cmd` or `.bat` runs through `cmd.exe /d /c`); a command with a directory part is a path, relative to the project root, and one that does not exist returns `error: the Go language server command '<full path>' does not exist; fix lsp.servers.go in settings`. `tsc --lsp` exists from TypeScript 7 on. With TypeScript 6 or earlier, use `typescript-language-server`:

```json
{
  "lsp": {
    "timeout": 60,
    "servers": {
      "typescript": { "command": "typescript-language-server", "args": ["--stdio"] }
    }
  }
}
```

## Settings

`lsp.timeout` is a positive integer in seconds, default 60. It bounds one call: starting the server when it is not running, waiting until it is ready, and the request. It is in the seeded user settings file and in [`/config`](../README.md#changing-settings-in-the-repl), where a change applies from the next start.

`lsp.servers.<id>` replaces the command of one built-in server: `command` (a non-blank string, required) and `args` (an array of strings, default none). The id is one of `csharp`, `go`, `python`, `rust` and `typescript`, matched ignoring case; any other id, an entry without `command`, an unknown key in an entry, or two ids in one file that differ only in letter case is a settings error that names the key, such as `lsp.servers.cobol` or `lsp.servers.go.command`. As for `mcp.servers`, a higher settings layer's entry replaces the lower entry for the same id as a whole, and the entries of other ids stay. There are no per-server `env` or `initializationOptions` settings and no `${VAR}` expansion: a server runs with CodeNinja's own environment. `lsp.servers` is not seeded into the user settings file and is not a `/config` key.

## Arguments

| Argument | Used by | Meaning |
|---|---|---|
| `operation` | all | `goToDefinition`, `goToImplementation`, `findReferences`, `hover`, `documentSymbol`, `workspaceSymbol`, `prepareCallHierarchy`, `incomingCalls` or `outgoingCalls`. |
| `file_path` | all | An absolute path to an existing source file. Its extension picks the server, and the tool opens it in that server; `documentSymbol` outlines it. |
| `line` | all but `documentSymbol` and `workspaceSymbol` | The 1-based line of the position. |
| `character` | the same | The 1-based column of the position, in UTF-16 code units. Give exactly one of `character` and `symbol`. |
| `symbol` | the same | An identifier on `line`. The position is its first whole-word occurrence on the line, else its first occurrence. |
| `query` | `workspaceSymbol` | The non-blank text to search the project's symbols for. |

The JSON schema checks what it can express: an unknown `operation`, a `line` or `character` below 1, an empty `symbol`, a blank `query` and an unknown argument fail before the tool runs, with `error: invalid arguments for LSP: <reason>`. Requirements the schema cannot express (the per-operation `line`, exactly one of `character` and `symbol`, and a missing `query`) are checked by the tool itself, and so is everything the schema checks, since some clients strip schema keywords. A bad argument returns one `error:` line that names it and starts no server:

- `error: line is required for <operation>`;
- `error: line <n> is past the end of <path> (<count> lines)`;
- `error: character <n> is past the end of line <line> of <path> (<length> characters)` (the position just after the last character is allowed);
- `error: symbol '<symbol>' is not on line <line> of <path>`;
- `error: provide exactly one of character or symbol for <operation>`;
- `error: query is required for workspaceSymbol and must not be blank` for a missing `query` (a blank one fails schema validation first);
- `error: symbol must not be blank` for a `symbol` of only whitespace;
- `error: operation must be one of goToDefinition, …, outgoingCalls`, `error: line must be a positive integer` and `error: character must be a positive integer`, which a session's schema validation answers first;
- `error: cannot read <path>: <reason>` when the file cannot be read;
- `error: LSP supports C#, Go, Python, Rust, TypeScript/TSX and JavaScript/JSX files: <path>` for any other file, and the usual `error: file_path must be an absolute path` and `error: file not found: <path>`.

## Results

Every location is `<absolute path>:<line>:<column>`, 1-based, and a location in a file is followed by `: ` and that line of the file, trimmed and cut at 200 characters with `…`. A location whose URI is not a `file:` URI (a decompiled or virtual document) is printed as that URI with its position and no source text. Symbol kinds are LSP `SymbolKind` names in lower case (`class`, `method`, `function`, `enummember`, …).

```text
findReferences, goToDefinition, goToImplementation:
/r/greet.go:4:6: func Greet(name string) string {
/r/main.go:6:14: fmt.Println(Greet("x"))

documentSymbol (inclusive line ranges, children indented two spaces per level):
/r/a.cs:3-46: class LanguageRegistry
  /r/a.cs:5-5: field _extensions

workspaceSymbol, prepareCallHierarchy:
/r/a.cs:3:21: class LanguageRegistry (in CodeNinja.CodeIntel)

incomingCalls (one line per call site, with the calling function):
/r/main.go:6:14: function main: fmt.Println(Greet("x"))

outgoingCalls (the called functions' definitions):
/r/greet.go:4:6: function Greet
```

- `findReferences` includes the declaration. Its lines, and those of `goToDefinition`, `goToImplementation`, `incomingCalls` and `outgoingCalls`, are sorted by path, line and column, with duplicates dropped. `workspaceSymbol` keeps the server's order.
- `hover` returns the hover text: a `MarkupContent` value, or the `MarkedString`s joined by blank lines (one with a language as a fenced code block).
- `(in …)` is the symbol's container (`workspaceSymbol`) or the item's detail (`prepareCallHierarchy`), when the server gives one.
- The call hierarchy operations use the first item `prepareCallHierarchy` returns for the position.
- More than 200 lines are cut to the first 200, followed by `… <n> more`.
- Nothing found is a plain line that names the operation and the position, such as `No references found at /r/x.go:4:6`, `No definition found at …`, `No symbols found in <path>` or `No symbols found for query '<query>'`.

## Readiness and sync

Many servers answer requests with empty results while they load the project, so before each request the tool waits until the server is ready: no work-done progress is in flight, and 500 ms have passed since the last progress began or ended. A server's first request also waits at least one second after `initialized`, so a server that announces its loading a moment later is not raced. Answers of `ContentModified` (-32801) and `ServerCancelled` (-32802) are retried within the timeout.

The tool needs no file watcher. Before each request it brings the server in sync with the disk:

- A document the tool has opened that changed on disk gets `textDocument/didChange` with its full text; one that was deleted gets `textDocument/didClose`.
- Every other file of the server that was created, changed or deleted since the previous request, or since the server started, goes in one `workspace/didChangeWatchedFiles`. The server's files are the ones repository discovery lists (ignore files respected) that have one of its extensions or are one of its project files (the table above), such as `go.mod` or `tsconfig.json`.
- The file of the call is opened with `textDocument/didOpen` when it is not open yet. Opened documents stay open.

So the server is told about every edit to those files, whether made by `Edit`, `Write`, the shell tool or another program, before the next request. A change is noticed by its size or modification time, so an edit that keeps both is missed until the file changes again. Files outside that set, such as ignored files that are not open or other configuration files, are never reported, and how a server reacts to a reported project-file change (reloading the project, for example) is up to the server.

## Lifecycle

A server starts on the first call that needs it, one per server id, in the project root with CodeNinja's environment. It receives `initialize` with CodeNinja's process id, the project root as `rootUri` and the one workspace folder, and UTF-16 positions, then `initialized`. Concurrent calls share one start, and the session's sub-agents use the same servers. Its stderr is kept as a 20-line tail that is never printed to the terminal; only an error result quotes it. Every request the server sends is answered: `null` for `window/workDoneProgress/create`, `client/registerCapability`, `client/unregisterCapability` and `window/showMessageRequest`, one `null` per item for `workspace/configuration` (so the server uses its defaults), `{ "applied": false }` for `workspace/applyEdit`, and method-not-found (-32601) for anything else.

When the REPL exits or a one-shot run ends, every server gets `shutdown` and then `exit`, and its process tree is killed; the whole shutdown takes at most about three seconds. A server that exits during the session is started again by the next call. Canceling a call (Ctrl+C) sends `$/cancelRequest` for its request and leaves the server running.

## Errors

Every failure is one `error:` line:

| Situation | Result |
|---|---|
| The command is not on `PATH` | `error: the Go language server 'gopls' was not found on PATH; install it or set lsp.servers.go in settings` |
| The command is a path that does not exist | `error: the Go language server command '/r/bin/gopls' does not exist; fix lsp.servers.go in settings` |
| The process cannot start | `error: the Go language server (gopls) could not start: <reason>` |
| The server lacks the operation's capability | `error: the Go language server (gopls) does not support goToImplementation` |
| `initialize` fails | `error: the Go language server (gopls) failed to start: <the server's message>` |
| The process exits (at start or later) | `error: the Go language server (gopls) exited: <its stderr tail>` |
| A request fails | `error: the Go language server (gopls) failed <method>: <the server's message>` |
| No answer within `lsp.timeout` | `error: the Go language server did not answer within 60 s` |
| Still loading when `lsp.timeout` runs out | `error: the Go language server is still loading the project (<progress title>)` |
| The file cannot be read | `error: cannot read <path>: <reason>` |
| Repository discovery fails for the sync | `error: repository discovery failed: <reason>` |
| A call made while the REPL is shutting down | `error: the session is ending` |
| Any other failure | `error: LSP failed: <reason>` |

After a failed start, an exit or a timeout, the next call tries again: a failed or exited server is started anew, and a server that timed out keeps running.
