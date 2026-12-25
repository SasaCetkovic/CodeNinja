# Native AOT build (experimental)

CodeNinja normally ships as a framework-dependent, RID-specific .NET tool (`dotnet pack`, see
[release.md](release.md)). On the `native-aot` branch (not merged into `master`), you can also publish it as a
self-contained Native AOT binary that needs no .NET runtime. Both the tool and the native binary run with
reflection-based `System.Text.Json` disabled.

Only `linux-arm64` has been built and verified. Notes about macOS and Windows below come from .NET documentation and
SDK targets and have not been tested.

## Building

Publish for your current machine with:

```bash
dotnet publish src/CodeNinja -c Release --use-current-runtime -p:PublishAot=true -o out/aot
```

Pass `-r <rid>` (`linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64`, `win-arm64`) instead of
`--use-current-runtime` to target another architecture on the same OS.

### Build requirements

- .NET 11 SDK. The first publish downloads the ILCompiler and Native AOT runtime NuGet packages.
- A native toolchain for the build OS:
  - Linux: `clang` or `gcc`, plus `objcopy` or `llvm-objcopy` to strip debug symbols (not needed with
    `-p:StripSymbols=false`). No zlib dev package is required because the AOT runtime package includes `libz.a`.
  - macOS: Xcode command line tools.
  - Windows: Visual Studio with the Desktop development with C++ workload.

### Output and runtime requirements

Keep the published files in one folder because the binary loads tree-sitter from its own directory:

- `CodeNinja` (Linux/macOS) or `CodeNinja.exe` (Windows). Rename or symlink it to `codeninja` to put it on `PATH`
  under the tool's command name.
- Tree-sitter native libraries for that RID (`libtree-sitter*.so`, `libtree-sitter*.dylib`, or `tree-sitter*.dll`).
- `CodeIntel/`, holding query licenses, provenance, and native-library notices.
- Debug symbols: `CodeNinja.dbg` (Linux), `CodeNinja.dSYM` (macOS), or `CodeNinja.pdb` (Windows). Leave them out when
  distributing and archive them per build for crash dumps, or pass `-p:StripSymbols=false` on Linux and macOS to keep
  them inside the binary.

The binary runs without a .NET runtime, though it still needs `git`, `bash`, and `rg` >= 15
([Prerequisites](../README.md#prerequisites)). On Linux, it links `libc` and `libm` directly and dynamically loads
system ICU (`libicu`, since `InvariantGlobalization` is not set) and OpenSSL (`libssl`, for HTTPS to providers, Jev,
and HTTP MCP servers). It also needs a glibc version at least as new as the build machine's.

## Verifying the build

`tests/run-all.sh --aot` publishes for the host RID into `e2e-out/aot` and runs the e2e harness against the binary
([Running the tests](../README.md#running-the-tests)). It fails if:

- the publish IL warnings do not match the exact known `TreeSitter.DotNet` pair (`IL3050` and `IL2091` on
  `TreeSitter.Native.MarshalArrayItem<T>`; any new, changed, or missing warning fails, which also catches a publish
  that stopped before the AOT compiler ran);
- any other `CS`, `NETSDK`, `MSB`, or `NU` warning appears in `e2e-out/aot/publish.log` (the Release AOT publish does
  not pass `-warnaserror`);
- the output is not a real native build (`CodeNinja.dll` or `CodeNinja.runtimeconfig.json` is present, or `CodeNinja`
  is not executable);
- any harness test is skipped.

Unless `--no-tool` is passed, the script also compares CLI output, written `HOME`/XDG files, and `logging.file` entries
against the installed tool (and the tool step verifies `System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault`
is `false` in `CodeNinja.runtimeconfig.json`).

To check AOT warnings manually:

```bash
log="$(mktemp)"
dotnet publish src/CodeNinja -c Release --use-current-runtime -p:PublishAot=true -p:TrimmerSingleWarn=false \
  --artifacts-path "$(mktemp -d)" > "$log" 2>&1 || { echo "publish failed (see $log)"; false; } &&
  grep "warning IL" "$log" | grep -v MarshalArrayItem
```

A clean publish prints nothing. If publish stops before the AOT compiler runs, it prints `publish failed` with the log
path.

## Measured comparison

Measured on 2026-12-19 on `linux-arm64` (OrbStack Ubuntu 26.04.1 LTS VM on Apple silicon, 12 vCPUs, 11 GiB RAM, .NET
SDK 11.0.101, runtime 11.0.1, ILCompiler 11.0.1, gcc 15.2.0), comparing the RID-specific tool (`e2e-out/tools`) against
the AOT binary (`e2e-out/aot`). Sizes are decimal MB (`10^6` bytes); memory is MiB.

| Metric | Tool (RID-specific) | AOT |
| --- | --- | --- |
| Package or publish folder | `codeninja.0.1.0.nupkg` 0.1 MB + `codeninja.linux-arm64.0.1.0.nupkg` 9.2 MB (`any` fallback: 55.6 MB) | 196.0 MB (97.4 MB without `CodeNinja.dbg`) |
| Installed size | 97.7 MB (host RID tree-sitter natives only) | 97.4 MB (without `CodeNinja.dbg`) |
| .NET runtime needed | Yes (84.4 MB for `Microsoft.NETCore.App` 11.0.1) | No |
| Binary / assemblies | 15 managed assemblies, 8.1 MB (`CodeNinja.dll` is 3.3 MB) | `CodeNinja` 28.6 MB (+ `CodeNinja.dbg` 98.6 MB) |
| Tree-sitter natives | 28 libraries (27 grammars + `libtree-sitter.so`), 68.7 MB | 28 libraries, 68.7 MB |
| Build time (median of 3) | `dotnet pack` all 7 RIDs: 25.3 s (`-r linux-arm64`: 3.6 s) | `dotnet publish -p:PublishAot=true`: 26.4 s |
| `--version` wall time (median of 21) | 50.1 ms | 10.9 ms |
| One-shot vs `fake_provider.py` (median of 21) | 364.1 ms | 26.9 ms |
| `--version` peak RSS (median of 21) | 56.1 MiB | 42.9 MiB |
| One-shot peak RSS (median of 21) | 119.7 MiB | 76.8 MiB |

Runtime timings and peak RSS are medians of 21 runs after two warm-ups. The one-shot runs `-p "Reply with OK"` against
`fake_provider.py` in an isolated single-file git repo (startup checks, settings, repo map, one request, and session
write). Build times used a warm NuGet cache and fresh artifacts folder, excluding `dotnet tool install`.

## Keeping the codebase AOT-compatible

`src/CodeNinja/CodeNinja.csproj` sets `IsAotCompatible=true`, so trim and AOT analyzers run on every build and fail
under `tests/run-all.sh`'s `-warnaserror` (`IL2026`, `IL3050`, `IL2091`). `PublishAot` stays a publish-time choice.

Both the product and test projects set `JsonSerializerIsReflectionEnabledByDefault=false`. Each component declares its
own `JsonSerializerContext` and passes generated `JsonTypeInfo<T>` properties directly instead of calling
`options.GetTypeInfo<T>()` (the one exception is `AIJsonUtilities.DefaultOptions.GetTypeInfo<ChatMessage>()` for
`Microsoft.Extensions.AI`'s `ChatMessage`). Missing `[JsonSerializable]` entries are compile errors. Logging and
diagnostics also avoid reflection-based config binding, using `[LoggerMessage]` events, `Utf8JsonWriter`, and component
JSON contexts.

CodeNinja's own types avoid free-form `object?` values. `Microsoft.Extensions.AI`'s `object?` slots
(`FunctionCallContent.Arguments`, `FunctionResultContent.Result`, `ChatMessage.AdditionalProperties`) go through
`Utilities/MeaiJson`: JSON-shaped values serialize directly, while unsupported CLR objects fail tool validation, record
`{"$unsupportedType":"<type>"}` on rejected or unexecuted calls, or throw `NotSupportedException` on strict calls (in
normal runs, wire arguments arrive as `JsonElement` and tool results are strings).

Because tests run with reflection-based JSON off too, ad-hoc anonymous fixtures in tests must pass `TestJson.Options`
(or use `TestJson.Serialize` / `TestJson.ToElement`). Calling `JsonSerializer` without it throws
`Reflection-based serialization has been disabled`.

## Compromises

### Platform builds and Linux containers

A native binary runs only on the OS and architecture it was built for. Cross-compiling between x64 and arm64 on the
same OS works when the cross-toolchain is installed, while cross-OS compilation is not supported. .NET 11 also raised
the minimum CPU baseline to `x86-64-v2` on x64 and `LSE` on Linux and Windows arm64.

For Linux CI, Microsoft publishes `mcr.microsoft.com/dotnet/sdk:11.0-<distro>-aot` images for `azurelinux3.0`,
`azurelinux4.0`, Ubuntu 26.04 (`resolute`), and Alpine (`alpine3.24`, `alpine3.25`), with none for Ubuntu 24.04
(`noble`). Build in `11.0-azurelinux3.0-aot` for broader glibc compatibility. Do not use `11.0-alpine-aot`:
`TreeSitter.DotNet` 1.3.0 ships no `linux-musl-*` native libraries.

### Tool packaging is still framework-dependent

`dotnet pack` ships RID-specific framework-dependent tool packages (six platform RIDs plus an `any` fallback) from one
machine. That already cuts the installed tool from ~735 MB to 97.7 MB, though users still need the .NET 11 runtime and
pay JIT startup.

To ship AOT tool packages in .NET 11, enable `PublishAot=true` alongside `<RuntimeIdentifiers>` (or
`<ToolPackageRuntimeIdentifiers>`): `dotnet pack` then builds the pointer package plus every AOT RID package the host
OS supports, and `dotnet pack -r any` turns AOT off for the fallback. A 3-OS CI matrix (Linux `azurelinux3.0-aot` x64 +
arm64, macOS arm64, Windows x64) builds all six native RIDs plus `any`; push the RID packages before the pointer
package.

### Known TreeSitter.DotNet warnings

`TreeSitter.DotNet` 1.3.0 triggers `IL3050` (`Marshal.SizeOf(Type)`) and `IL2091` (`Marshal.PtrToStructure<T>`) on
`TreeSitter.Native.MarshalArrayItem<T>` with `-p:TrimmerSingleWarn=false` (or `IL2104` and `IL3053` summaries in a
default publish). They are left unsuppressed and the package is unmodified. On 1.3.0, IL inspection shows all five
callers pass blittable `SequentialLayout` structs (`ushort`, `TSQueryCapture`, `TSQueryPredicateStep`, `TSRange`), and
`CodeParsingTests` exercises the `QueryMatch` and `QueryPattern` paths in the native binary on every `--aot` run. If a
package upgrade or another RID changes this pair, `tests/run-all.sh --aot` fails; inspect the callers for non-blittable
types and update this note if the set changes.

### Features not yet run in the native binary

The offline e2e harness (`fake_provider.py` Chat Completions) covers CLI basics, code parsing (repo map, symbols,
syntax diagnostics), PATH isolation, stdio MCP servers, skills, hooks, sub-agents, plan mode, resume, and
`logging.file`. The `anthropic` protocol client was verified manually on an earlier build.

These features have not been run in the native binary:

- `responses` protocol client
- Jev HTTP client
- `LSP` tool language-server client
- HTTP MCP servers
- ChatGPT sign-in (`codeninja login chatgpt` and token refresh)
- External runners (`claude`, `agy`, `codex`, `opencode`)
- Interactive `claude` tmux panes and the `claude-relay` Unix domain socket server/client
- `tmux` panes (`tmux.enabled`, `tmux.statusPane`)
- Shared session chat (`SessionChat`, `ChatPost`/`ChatRead`), sub-agent questions (`RequestInput`/question panes), and
  `HerdrReporter`
- `--add-dir` / `/add-dir` and real `pwsh` execution

Their xunit tests run with reflection-based JSON off, which validates serialization metadata, not trimming or native
interop in an AOT binary. Because `tests/run-all.sh --aot` is opt-in, changes can pass `tests/run-all.sh` and still
break AOT. Run `tests/run-all.sh --aot` after changing serialization, P/Invoke, TreeSitter, process/socket code, or
package versions, and test any feature above in the native binary before relying on it.
