# Native AOT build

Native AOT compiles CodeNinja into a standalone binary that runs without a .NET runtime.

## Building

Publish for your current machine:

```bash
dotnet publish src/CodeNinja -c Release --use-current-runtime -p:PublishAot=true -o out/aot
```

To target another architecture on the same OS, replace `--use-current-runtime` with `-r <rid>` (`linux-x64`,
`linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64`, `win-arm64`).

### Build requirements

- .NET 11 SDK (first publish downloads the ILCompiler and Native AOT runtime packages).
- A native toolchain for the build OS:
  - Linux: `clang` or `gcc`, plus `objcopy` or `llvm-objcopy` unless you pass `-p:StripSymbols=false`. No zlib dev
    package is needed (`libz.a` comes with the AOT runtime package).
  - macOS: Xcode command line tools.
  - Windows: Visual Studio with the Desktop development with C++ workload.

### Output and runtime requirements

Keep all published files in one folder because the binary loads tree-sitter from its own directory:

- `CodeNinja` (Linux/macOS) or `CodeNinja.exe` (Windows). Rename or symlink it to `codeninja` on `PATH`.
- Tree-sitter native libraries for the target RID (`libtree-sitter*.so`, `libtree-sitter*.dylib`, or
  `tree-sitter*.dll`).
- `CodeIntel/` (query licenses and notices).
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

- publish IL warnings do not match the expected [`TreeSitter.DotNet` pair](#known-treesitterdotnet-warnings), catching
  both new warnings and publishes that stop before AOT compilation;
- any `CS`, `NETSDK`, `MSB`, or `NU` warning appears in `e2e-out/aot/publish.log` (the AOT publish does not pass
  `-warnaserror`);
- the output is not a native build (`CodeNinja.dll` or `CodeNinja.runtimeconfig.json` exists, or `CodeNinja` is not
  executable);
- any harness test is skipped.

Unless `--no-tool` is passed, it also diffs CLI output, `HOME`/XDG files, and `logging.file` entries against the
installed tool (and checks that reflection JSON is disabled in the tool's `CodeNinja.runtimeconfig.json`).

To check AOT warnings manually:

```bash
log="$(mktemp)"
dotnet publish src/CodeNinja -c Release --use-current-runtime -p:PublishAot=true -p:TrimmerSingleWarn=false \
  --artifacts-path "$(mktemp -d)" > "$log" 2>&1 || { echo "publish failed (see $log)"; false; } &&
  grep "warning IL" "$log" | grep -v MarshalArrayItem
```

A clean publish prints nothing.

## Measured comparison

Measured 2026-12-19 on `linux-arm64` (Ubuntu 26.04.1 LTS VM on Apple silicon, 12 vCPUs, 11 GiB RAM, .NET SDK 11.0.101,
runtime 11.0.1, ILCompiler 11.0.1, gcc 15.2.0), comparing the RID-specific tool to the AOT binary. Sizes are decimal
MB; memory is MiB.

| Metric | Tool (RID-specific) | AOT |
| --- | --- | --- |
| Package / publish folder | 0.1 MB + 9.2 MB nupkgs (`any`: 55.6 MB) | 196.0 MB (97.4 MB without `.dbg`) |
| Installed size | 97.7 MB | 97.4 MB (without `.dbg`) |
| .NET runtime needed | Yes (84.4 MB) | No |
| Binary / assemblies | 15 assemblies, 8.1 MB | `CodeNinja` 28.6 MB (+ 98.6 MB `.dbg`) |
| Tree-sitter natives | 28 libraries, 68.7 MB | 28 libraries, 68.7 MB |
| Build time (median of 3) | `dotnet pack` all 7 RIDs: 25.3 s (`-r linux-arm64`: 3.6 s) | `dotnet publish -p:PublishAot=true`: 26.4 s |
| `--version` wall time | 50.1 ms | 10.9 ms |
| One-shot wall time | 364.1 ms | 26.9 ms |
| `--version` peak RSS | 56.1 MiB | 42.9 MiB |
| One-shot peak RSS | 119.7 MiB | 76.8 MiB |

Timings and peak RSS are medians of 21 runs after two warm-ups (one-shot runs `-p "Reply with OK"` against
`fake_provider.py` in a single-file git repo). Build times used a warm NuGet cache and fresh artifacts folder, excluding
`dotnet tool install`.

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

For Linux CI, build in `mcr.microsoft.com/dotnet/sdk:11.0-azurelinux3.0-aot` for broad glibc compatibility (Microsoft
has no Ubuntu 24.04 `noble` AOT image, only `azurelinux3.0`, `azurelinux4.0`, Ubuntu 26.04 `resolute`, and Alpine). Do
not use `11.0-alpine-aot`: `TreeSitter.DotNet` 1.3.0 has no `linux-musl-*` native libraries.

### Tool packaging is still framework-dependent

`dotnet pack` ships RID-specific framework-dependent tool packages (six platform RIDs plus an `any` fallback) from one
machine. That cuts the install from ~735 MB to 97.7 MB, though users still need the .NET 11 runtime and pay JIT
startup.

To ship AOT tool packages in .NET 11, enable `PublishAot=true` with `<RuntimeIdentifiers>` (or
`<ToolPackageRuntimeIdentifiers>`). `dotnet pack` then builds the pointer package plus every AOT RID package the host
OS supports, while `dotnet pack -r any` disables AOT for the fallback. Building all six native RIDs plus `any` takes a
3-OS CI matrix (Linux `azurelinux3.0-aot` x64 + arm64, macOS arm64, Windows x64); push RID packages before the pointer
package.

### Known TreeSitter.DotNet warnings

`TreeSitter.DotNet` 1.3.0 emits `IL3050` and `IL2091` on `TreeSitter.Native.MarshalArrayItem<T>` under
`-p:TrimmerSingleWarn=false` (summarized as `IL2104` and `IL3053` by default). We leave them unsuppressed and the
package unmodified: on 1.3.0, IL inspection shows all five callers pass blittable `SequentialLayout` structs, and
`CodeParsingTests` exercises the query paths in the native binary on every `--aot` run. If an upgrade or another RID
changes this pair, `tests/run-all.sh --aot` fails; check the callers for non-blittable types and update this note.

### Features not yet run in the native binary

The offline e2e harness (`fake_provider.py` Chat Completions) covers CLI basics, code parsing (repo map, symbols,
syntax diagnostics), PATH isolation, stdio MCP servers, skills, hooks, sub-agents, plan mode, resume, and
`logging.file`. The `anthropic` protocol client was verified manually on an earlier build.

Not yet run in the native binary:

- `responses` protocol client
- Jev HTTP client
- `LSP` tool client
- HTTP MCP servers
- ChatGPT sign-in (`codeninja login chatgpt` and token refresh)
- External runners (`claude`, `agy`, `codex`, `opencode`)
- Interactive `claude` and `agy` tmux panes and the `interactive-relay` Unix socket
- `tmux` panes (`tmux.enabled`, `tmux.statusPane`)
- Shared session chat (`SessionChat`, `ChatPost`/`ChatRead`), sub-agent questions (`RequestInput`/question panes), and
  `HerdrReporter`
- `--add-dir` / `/add-dir` and real `pwsh` execution

Their xunit tests run with reflection JSON off, which checks serialization metadata but not AOT trimming or native
interop. Since `--aot` is opt-in, changes can pass `tests/run-all.sh` and still break AOT; run `tests/run-all.sh --aot`
after changing serialization, P/Invoke, TreeSitter, process/socket code, or package versions, and test any feature
above in the native binary before relying on it.
