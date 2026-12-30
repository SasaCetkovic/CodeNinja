# Native AOT build

Native AOT compiles CodeNinja into a standalone binary for one OS and architecture. It runs without a separate
.NET runtime. In contrast, `dotnet pack src/CodeNinja -c Release` produces a single portable, framework-dependent
.NET tool package. It runs on .NET 11 and needs no RID-specific packages.

## Building

Publish for your current machine:

```bash
dotnet publish src/CodeNinja -c Release --use-current-runtime -warnaserror \
  -p:PublishAot=true -p:TrimmerSingleWarn=false -o out/aot
```

To target another architecture on the same OS, replace `--use-current-runtime` with `-r <rid>` (`linux-x64`,
`linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64`, `win-arm64`).

### Build requirements

- .NET 11 SDK. The first publish downloads the ILCompiler and Native AOT runtime packages from NuGet. As in a normal
  build, MSBuild also downloads the Razor and Swift grammar inputs from GitHub on first use and verifies their SHA-256
  hashes. See [Tree-sitter grammars and queries](tree-sitter-grammars.md) for the pins.
- A native toolchain for the build OS:
  - Linux: `clang` or `gcc`, plus `objcopy` or `llvm-objcopy` unless you pass `-p:StripSymbols=false`. No zlib dev
    package is needed (`libz.a` comes with the AOT runtime package).
  - macOS: Xcode command line tools.
  - Windows: Visual Studio with the Desktop development with C++ workload.

### Output and runtime requirements

The AOT compiler includes the parser and all grammars in the executable. Both the tool and the AOT build use
`TreeSitter.Managed` 1.0.0, 14 direct `TreeSitter.Managed.Grammars.*` NuGet packages and the `CodeNinja.Grammars`
project for generated Razor and Swift. Neither build loads native tree-sitter libraries or grammar sidecars at runtime.

The publish folder contains:

- `CodeNinja` (Linux/macOS) or `CodeNinja.exe` (Windows). Rename or symlink it to `codeninja` on `PATH`.
- `CodeIntel/` (grammar and query licenses and provenance). Include these notices when redistributing the binary.
- Debug symbols: `CodeNinja.dbg` (Linux), `CodeNinja.dSYM` (macOS), or `CodeNinja.pdb` (Windows). Exclude them from
  distributions and archive per build for crash dumps, or pass `-p:StripSymbols=false` on Linux/macOS to keep them in
  the binary.

CodeNinja still needs `git`, `bash`, and `rg` >= 15 ([Prerequisites](../README.md#prerequisites)). On Linux, it also
needs system ICU (`libicu`, since `InvariantGlobalization` is not set), OpenSSL (`libssl`), and glibc at least as new
as the build machine's.

## Verifying the build

`tests/run-all.sh --aot` publishes for the host RID into `e2e-out/aot` and runs the e2e harness against the binary
([Running the tests](../README.md#running-the-tests)). The harness requires `pwsh` on `PATH` even with `--no-tool`.
The run fails if:

- the publish fails under `-warnaserror` or any `IL`, `CS`, `NETSDK`, `MSB`, or `NU` warning appears in
  `e2e-out/aot/publish.log`. `TrimmerSingleWarn=false` reports trim and AOT warnings by call site, including those
  in dependencies. No IL warnings are allowed or suppressed;
- the output is not a native build (`CodeNinja.dll` or `CodeNinja.runtimeconfig.json` exists, or `CodeNinja` is not
  executable), or it contains native tree-sitter libraries or optional grammar sidecars;
- any harness test is skipped. The fake-provider `Symbols` smoke test requires Razor, Swift and TOML outlines on
  every platform.

Unless `--no-tool` is passed, the script requires exactly one local `.nupkg`. It checks the installed tool for
`tools/net11.0/any/CodeNinja.runtimeconfig.json` with reflection-based JSON disabled and rejects native grammar
sidecars. It then compares CLI output, `HOME`/XDG files, and `logging.file` entries between the two builds.

To check warnings manually, run the publish command above with `--artifacts-path "$(mktemp -d)"` to force a fresh
build. The publish must succeed with no warnings.

## Keeping the codebase AOT-compatible

`src/CodeNinja/CodeNinja.csproj` sets `IsAotCompatible=true`, so trim and AOT analyzers (`IL2026`, `IL3050`, `IL2091`)
run on every build and fail under `tests/run-all.sh`'s `-warnaserror`. `PublishAot` stays opt-in at publish time.

Both the product and test projects set `JsonSerializerIsReflectionEnabledByDefault=false`. Declare a
`JsonSerializerContext` per component and pass generated `JsonTypeInfo<T>` properties directly instead of calling
`options.GetTypeInfo<T>()` (the only exception is `AIJsonUtilities.DefaultOptions.GetTypeInfo<ChatMessage>()`), so
missing `[JsonSerializable]` entries fail at compile time. For logging and diagnostics, avoid reflection-based config
binding and use `[LoggerMessage]`, `Utf8JsonWriter`, and component JSON contexts.

Avoid free-form `object?` values on CodeNinja's own types. Route `Microsoft.Extensions.AI`'s `object?` slots
(`FunctionCallContent.Arguments`, `FunctionResultContent.Result`, `ChatMessage.AdditionalProperties`) through
`Utilities/MeaiJson`, which serializes JSON-shaped values and rejects unsupported CLR objects.

In tests, pass `TestJson.Options` (or `TestJson.Serialize` / `TestJson.ToElement`) for ad-hoc anonymous fixtures; plain
`JsonSerializer` calls throw.

## Compromises

### Platform builds and Linux containers

Native binaries run only on their target OS and architecture. Same-OS cross-compilation between x64 and arm64 works
when the cross-toolchain is installed; cross-OS compilation is not supported. .NET 11 requires `x86-64-v2` on x64 and
`LSE` on Linux and Windows arm64.

For Linux CI, build in `mcr.microsoft.com/dotnet/sdk:11.0-azurelinux3.0-aot` for broad glibc compatibility. Removing
native tree-sitter libraries does not make the AOT executable portable between glibc and musl distributions.

### Features not yet run in the native binary

The offline e2e harness (`fake_provider.py` Chat Completions) covers CLI basics, code parsing (repo map, symbols,
syntax diagnostics), PATH isolation, real `pwsh` execution, stdio MCP servers, skills, hooks, sub-agents, plan mode,
resume, and `logging.file`. The `anthropic` protocol client was verified manually on an earlier build.

Not yet run in the native binary:

- `responses` protocol client
- Jev HTTP client
- `LSP` tool client
- HTTP MCP servers
- ChatGPT sign-in (`codeninja login chatgpt` and token refresh)
- External runners (`claude`, `agy`, `codex`, `opencode`)
- Interactive `claude` and `agy` panes (tmux or Herdr) and the `interactive-relay` Unix socket
- `tmux` panes (`tmux.enabled`, `tmux.statusPane`)
- [Herdr](herdr.md) lifecycle reporting, metadata and native viewer panes
- Shared session chat (`SessionChat`, `ChatPost`/`ChatRead`) and sub-agent questions (`RequestInput`/question panes)
- `--add-dir` / `/add-dir`

Their xunit tests run with reflection JSON off, which checks serialization metadata but not AOT trimming or native
interop. Since `--aot` is opt-in, changes can pass `tests/run-all.sh` and still break AOT; run `tests/run-all.sh --aot`
after changing serialization, P/Invoke, TreeSitter, process/socket code, or package versions, and test any feature
above in the native binary before relying on it.
