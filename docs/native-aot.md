# Native AOT build (experimental)

CodeNinja ships as a framework-dependent RID-specific .NET tool (`dotnet pack`, see [release.md](release.md)). On the
`native-aot` branch, which is not merged into `master`, the same source also publishes as a Native AOT binary: one
self-contained executable per platform that needs no .NET runtime. AOT is chosen only at publish time, while both the
tool and the native binary run with reflection-based System.Text.Json disabled and compile-time source-generated
metadata everywhere (see [What changed](#what-changed)). This page covers how to build the binary, what the code does
so both builds are reflection-free and strongly typed, what it costs and gains measured on .NET 11, and every
compromise found.

Only `linux-arm64` was built and verified (see [Measured comparison](#measured-comparison)). What this page says
about other platforms comes from the .NET documentation and SDK targets and was not tried.

## Build

```bash
dotnet publish src/CodeNinja -c Release --use-current-runtime -p:PublishAot=true -o out/aot
```

`--use-current-runtime` builds for the machine you build on. To name the platform instead, pass `-r <rid>` with a
runtime identifier (RID) of the build machine's OS (`linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64`,
`win-arm64`). The output folder holds:

- the binary, named after the assembly: `CodeNinja` on Linux and macOS, `CodeNinja.exe` on Windows. The tool's
  `codeninja` command name does not apply here; link or rename the binary to put it on `PATH` as `codeninja`;
- the tree-sitter native libraries of that RID (`libtree-sitter*.so` on Linux, `libtree-sitter*.dylib` on macOS,
  `tree-sitter*.dll` on Windows);
- `CodeIntel/`, the query licenses and provenance and the native-library notices that the tool package also carries;
- the native debug symbols: `CodeNinja.dbg` on Linux, a `CodeNinja.dSYM` folder on macOS, `CodeNinja.pdb` on Windows
  (see [Debug symbols](#debug-symbols)).

Keep these files in one folder. The binary loads the tree-sitter libraries from its own directory. At run time it
needs `git`, `bash` and `rg` >= 15, as the tool does ([Prerequisites](../README.md#prerequisites)), but no .NET
runtime. A Linux binary links only `libc` and `libm` directly (`ldd`) and dynamically loads two system libraries the
.NET runtime also needs there:

- ICU (`libicu`), for globalization, since the project does not set `InvariantGlobalization`;
- OpenSSL (`libssl`), for every HTTPS request to a provider, Jev or an HTTP MCP server.

Building needs:

- the .NET 11 SDK. The first publish downloads the ILCompiler and Native AOT runtime packages from NuGet
  (`microsoft.dotnet.ilcompiler`, `runtime.<rid>.microsoft.dotnet.ilcompiler` and
  `microsoft.netcore.app.runtime.nativeaot.<rid>`, `11.0.1` here);
- a native toolchain for the build OS:
  - Linux: `clang`, or `gcc`, which the ILCompiler falls back to when `clang` is missing (this machine linked with gcc
    15.2), and `objcopy` (binutils) or `llvm-objcopy`, which the publish uses to strip the symbols into `CodeNinja.dbg`
    (not needed with `-p:StripSymbols=false`, see [Debug symbols](#debug-symbols)). No zlib development package is
    needed: the ILCompiler links the `libz.a` that the Native AOT runtime package ships, and links the system zlib
    only when that file is missing;
  - macOS: the Xcode command line tools;
  - Windows: Visual Studio with the Desktop development with C++ workload.

`tests/run-all.sh --aot` publishes for the host RID into `e2e-out/aot` and runs the e2e harness against the binary
([Running the tests](../README.md#running-the-tests)). The step fails:

- unless the publish's IL warnings are exactly the known pair, one IL3050 and one IL2091 on
  `TreeSitter.Native.MarshalArrayItem<T>` (see [TreeSitter warning](#treesitter-warning)). A new warning fails it,
  and so does a pair that changes or disappears, which also catches a publish that never reached the AOT compiler;
- on any other warning in the publish log: a compiler (`CS`), SDK (`NETSDK`), MSBuild (`MSB`) or NuGet (`NU`)
  warning. The publish builds Release without `-warnaserror`, which would turn the known IL pair into errors, so a
  warning that appears only in the Release or AOT build would otherwise pass while the Debug build step is clean. The
  step prints the warning lines and the log path (`e2e-out/aot/publish.log`);
- when the output holds a managed `CodeNinja.dll` or a `CodeNinja.runtimeconfig.json`, or `CodeNinja` is not an
  executable file, that is, when the publish is not a native build;
- on any skipped harness test.

When the tool step ran too (no `--no-tool`), the step sets `E2E_REFERENCE_CMD` to the installed tool, and the
harness's `CliBasicsTests` (`tests/e2e/harness/test_cli.py`) then run `--version`, `--help`, `prompt list`,
`profiles` and `profiles defaults` with both, each in fresh isolated folders of its own, and require the same exit
code, stdout and stderr and the same files, by relative path and contents, written under `HOME` and the XDG folders;
`OperatorLogTests` runs its `logging.file` one-shot with both and requires the same exit code and stdout and the same
logged entries (level, category and event, in order). With `--no-tool` there is no tool to compare with, so nothing is
compared (and nothing is skipped); the step says so. The tool step itself fails unless the installed tool's
`CodeNinja.runtimeconfig.json` sets `System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault` to `false` (see
[What changed](#what-changed)).

To check the warnings by hand:

```bash
log="$(mktemp)"
dotnet publish src/CodeNinja -c Release --use-current-runtime -p:PublishAot=true -p:TrimmerSingleWarn=false \
  --artifacts-path "$(mktemp -d)" > "$log" 2>&1 || { echo "publish failed (see $log)"; false; } &&
  grep "warning IL" "$log" | grep -v MarshalArrayItem
```

When the publish succeeds, the command prints nothing. A failed publish prints `publish failed` instead, because an
empty grep says nothing about a publish that stopped before the AOT compiler ran. The `MarshalArrayItem` warnings
come from TreeSitter.DotNet (see [TreeSitter warning](#treesitter-warning)); `tests/run-all.sh --aot` also requires
both of them to be there.

## What changed

Native AOT has no runtime code generation and keeps only the code it can see is used. In this codebase that affects
System.Text.Json. Its reflection-based serializer is disabled in both the native binary and the framework-dependent
tool, and every wire and persistence shape is represented by typed C# records, C# 15 unions and closed polymorphic
hierarchies backed by compile-time source-generated metadata.

- **Analyzers in every build.** `src/CodeNinja/CodeNinja.csproj` sets `IsAotCompatible=true`, so the trim and AOT
  analyzers run in the normal build. Under the `-warnaserror` build of `tests/run-all.sh`, any call site the analyzers
  see needing reflection (IL2026, IL3050, IL2091) is an error. `PublishAot` stays a publish-time choice; the project
  sets `<RuntimeIdentifiers>linux-x64;linux-arm64;osx-x64;osx-arm64;win-x64;win-arm64;any</RuntimeIdentifiers>` so
  `dotnet pack` ships RID-specific framework-dependent tool packages (see [Tool packaging](#tool-packaging-is-framework-dependent)).
- **Reflection-based JSON off at run time.** The product and the test project set
  `JsonSerializerIsReflectionEnabledByDefault=false`. The framework-dependent tool and the xunit test host therefore
  have the native binary's JSON behaviour. `ReflectionSwitchTests` checks the switch in the product's runtimeconfig,
  and the tool step of `tests/run-all.sh` in the installed tool's.
- **Compile-time typed metadata per component.** Every component declares its own `JsonSerializerContext` following
  the architecture spine and exposes static context singletons configured for each escaping/naming profile (for example
  `SettingsJsonContext.Read`, `SettingsJsonContext.Write`, `AgentsJsonContext.Wire`, `AgentsJsonContext.Diagnostics`,
  `CliJsonContext.Relaxed`). Every product serializer call names the generated `JsonTypeInfo<T>` property directly
  (such as `CommonJsonContext.Relaxed.Int32` or `ProvidersJsonContext.Default.ChatCompletionsRequest`), so forgetting
  a `[JsonSerializable]` entry is a compile error rather than a runtime failure. There are no runtime
  `options.GetTypeInfo<T>()` lookups anywhere in CodeNinja's own code (the only one in the assembly is
  `AIJsonUtilities.DefaultOptions.GetTypeInfo<ChatMessage>()` for Microsoft.Extensions.AI's own `ChatMessage` metadata
  in `Session/SessionStore.cs`).
  - `Utilities/CommonJsonContext`: BCL primitives, string collections, `Dictionary<string, JsonElement>`, `JsonElement`,
    `JsonNode` (`Default`, `Relaxed`, `AllowTrailingCommas`) — no `object` or `Dictionary<string, object?>`;
  - `Config/SettingsJsonContext`: `Settings`, `HookSettings`, `McpServerSettings` (`Default`, `Read`, `Write`);
    `Profile.Extras` is typed as `Dictionary<string, JsonElement>?`;
  - `Hooks/HookModels.cs` (`HookJsonContext`): `HookStdinPayload` (whose `tool_input` and `tool_response` are
    `JsonElement?`), `HookRunFields`, and `AskBrakePoint.State`; `HookContext.ToolInput` is `JsonElement?` and
    `HookContext.ToolResponse` is `string?`;
  - `Providers/ProvidersJsonContext` & `Providers/WireModels.cs`: typed request DTOs for Chat Completions, Anthropic
    Messages (including replay entries) and Responses — using C# 15 `union` (`ChatCompletionsToolChoice`,
    `ResponsesToolChoice`), `closed record` polymorphic hierarchies (`ChatCompletionsMessage`, `AnthropicContentBlock`,
    `AnthropicRecordedEntry`, `ResponsesInputItem`), and `[JsonExtensionData]` for profile `extras` — plus the
    `ProviderCallRecord` and `DiscardedAttempt` diagnostics records;
  - `Decisions/DecisionsJsonContext` & `Jev/JevJsonContext`: `DecisionState` (C# 15 `union(JsonObject, string)` so
    structured states within the 32-level depth boundary reach Jev directly with no JSON-string round-tripping, deeper
    structured states serialize to text in both `DecisionLimits` and `JevWire`, and explicit `string` states stay
    text), `DecisionQuestionWire` (`closed record` polymorphism for `noul`, `choice`, `score`), `JevRequest`, and
    `DecisionLogEntry` (whose `Chosen` is `JsonElement?`, formatted by each decision point's `FormatChosen` inside
    `DecisionRunner`'s guarded logging path);
  - `Search/SearchJsonContext`, `Agents/AgentsJsonContext`, `Skills/SkillsJsonContext`: each decision point's state
    records and chosen diagnostic records (`SearchRerankChoice`, `ChildRouteOpinion`);
  - `Mcp/McpJsonContext`: `McpStderrDiagnostic`;
  - `Lsp/LspJsonContext`: JSON-RPC 2.0 envelopes (`JsonRpcResponseEnvelope` closed hierarchy echoing opaque
    `JsonElement` peer IDs verbatim, including numbers outside `Int64`) and every LSP parameter and reply payload;
  - `Session/SessionJsonContext`: `PrefixHashes`, `CanonicalToolEntry`, `SessionChatLine` (`closed record` hierarchy
    for `header`, `msg`, `question`, `resolution`, `cursor`), and rendered session-chat messages/questions;
  - `Cli/CliJsonContext`: `JsonLineEvent` (`closed record` hierarchy for all 13 `--output-format jsonl` events),
    Claude relay and hook-settings payloads, `QuestionFork` context payloads, and `ToolEstimateDto`.
- **Strict MEAI `object?` boundary.** `Microsoft.Extensions.AI` types `FunctionCallContent.Arguments` as
  `IDictionary<string, object?>?` and `FunctionResultContent.Result` as `object?`. `Utilities/MeaiJson` handles that
  one boundary strictly: JSON elements/nodes/documents, primitives, byte arrays, sequences and string-keyed maps of
  JSON values are written straight to UTF-8 JSON, and any non-JSON CLR type throws `NotSupportedException` instead of
  silently stringifying (see [MEAI `object?` boundary](#meai-object-boundary)). `JsonValues` provides typed
  `JsonElement` constructors and canonical key-sorted JSON output.
- **Diagnostics fields.** Each diagnostics event is a source-generated `[LoggerMessage]` method in
  `Config/DiagnosticEvents.cs`, logged through an `ILogger` the container injects; its template's placeholders are the
  fields, in the order they are written. `SessionLogProvider` writes diagnostics events to the innermost
  `SessionLogContext` log scope and `FileLogProvider` writes filtered entries to the `logging.file` operator log, both
  via `Utf8JsonWriter` and `DiagnosticState` without `Microsoft.Extensions.Logging.Configuration` or reflection-based
  configuration binding (`Cli/CodeNinjaLogging.cs` translates `logging.logLevel` to `LoggerFilterOptions` rules in
  code). Typed `IDiagnosticFields` records (`DecisionLogEntry`, `HookRunFields`, `ProviderCallRecord`,
  `DiscardedAttempt`, `McpStderrDiagnostic`) serialize themselves through their component's camelCase
  `JsonSerializerContext.Diagnostics` singleton.

## Measured comparison

Measured on 2026-12-19, on this branch after moving to .NET 11, typed wire models and RID-specific tool packages, on
one machine: an OrbStack Linux VM (Ubuntu 26.04.1 LTS, kernel 7.2.12) on Apple silicon, `linux-arm64`, 12 vCPUs,
11 GiB RAM, .NET SDK `11.0.101`, runtime `Microsoft.NETCore.App` `11.0.1`, ILCompiler `11.0.1`, gcc `15.2.0`. "Tool"
is the RID-specific package `tests/run-all.sh` packs and installs into `e2e-out/tools`, started through its
`codeninja` shim. "AOT" is the binary `tests/run-all.sh --aot` publishes into `e2e-out/aot`. Sizes are in MB
(`10^6` bytes), memory in MiB.

| | Tool (RID-specific) | AOT |
| --- | --- | --- |
| Package or publish folder | `codeninja.0.1.0.nupkg`: 0.1 MB (pointer) + `codeninja.linux-arm64.0.1.0.nupkg`: 9.2 MB (`any` fallback: 55.6 MB) | publish folder: 196.0 MB, 97.4 MB without `CodeNinja.dbg` |
| Installed size | 97.7 MB (`e2e-out/tools/bin`), carrying only `linux-arm64` tree-sitter natives | the publish folder (97.4 MB without `CodeNinja.dbg`) |
| .NET runtime needed | yes: `Microsoft.NETCore.App` 11.0.1 is 84.4 MB | no |
| Program | 15 managed assemblies, 8.1 MB, of which `CodeNinja.dll` is 3.3 MB | `CodeNinja` 28.6 MB, plus `CodeNinja.dbg` 98.6 MB |
| Tree-sitter natives | host RID only: 28 libraries (27 grammars and `libtree-sitter.so`), 68.7 MB (`any` fallback carries all 9 RIDs) | host RID only: 28 libraries (27 grammars and `libtree-sitter.so`), 68.7 MB |
| Build time (median of 3, warm NuGet cache, fresh artifacts folder) | `dotnet pack` (all 7 RIDs + pointer): 25.3 s (`dotnet pack -r linux-arm64`: 3.6 s) | `dotnet publish -p:PublishAot=true`: 26.4 s |
| `--version`, median wall time of 21 runs | 50.1 ms | 10.9 ms |
| One-shot against the fake provider, median wall time of 21 runs | 364.1 ms | 26.9 ms |
| `--version`, peak RSS (median of 21) | 56.1 MiB | 42.9 MiB |
| One-shot against the fake provider, peak RSS (median of 21) | 119.7 MiB | 76.8 MiB |

How it was measured:

- The sizes are those of the files `tests/run-all.sh --aot` left in `e2e-out/` (`e2e-out/tools/nupkg`,
  `e2e-out/tools/bin`, `e2e-out/aot/bin`), summed file by file; the managed assemblies are the `*.dll` files under
  `tools/net11.0/linux-arm64`, and the runtime is `/usr/lib/dotnet/shared/Microsoft.NETCore.App/11.0.1`.
- The one-shot is `-p "Reply with OK"` with a profile pointing at `fake_provider.py`, scripted to answer `OK` to every
  request, in a git repository with one Python file and isolated `HOME`, XDG folders and `CODENINJA_PROJECT_ROOT`.
  Each run runs the startup checks (`git`, `bash`, `rg`), loads settings, builds the repo map, sends one request and
  writes the session file.
- Each figure comes after two warm-up runs, from `python3 -I` timing every child process with `time.perf_counter` and
  reading `ru_maxrss` from `os.wait4`; the table is Pass 1 (tool first).
- Pass 2 (AOT first) gave 49.9 ms / 56.2 MiB and 362.3 ms / 119.8 MiB for the tool, and 10.4 ms / 42.9 MiB and
  27.7 ms / 75.2 MiB for AOT.
- Build times (fresh `--artifacts-path`, warm NuGet cache) were 41.0, 25.3 and 24.6 s for all-RID `dotnet pack`; 3.5,
  3.7 and 3.6 s for single-RID `dotnet pack -r linux-arm64`; and 26.7, 26.1 and 26.4 s for AOT publish (with
  `-p:TrimmerSingleWarn=false`). `dotnet tool install` is not included.

## Compromises

### One build per platform, no cross-OS compile

- **Cost:** a native binary runs only on the OS and architecture it was built for. The SDK can cross-compile between
  x64 and arm64 when the toolchain for the other architecture is installed, but it cannot compile across operating
  systems. A Linux binary also needs the glibc version it was built against (or newer), and .NET 11 raised the minimum
  CPU baseline to `x86-64-v2` on x64 and `LSE` on Linux/Windows arm64.
- **When it applies:** to anyone who distributes native binaries, which needs a build per OS on matching machines, CI
  runners or, for Linux, `mcr.microsoft.com/dotnet/sdk:11.0-<distro>-aot` containers. 11.0 has AOT images for
  `azurelinux3.0`, `azurelinux4.0`, Ubuntu 26.04 (`resolute`) and Alpine (`alpine3.24`, `alpine3.25`), and none for
  Ubuntu 24.04 (`noble`). **Do not use `11.0-alpine-aot` for CodeNinja:** `TreeSitter.DotNet 1.3.0` ships no
  `linux-musl-*` native libraries (only glibc `linux-x64`/`linux-arm64`/`linux-arm`/`linux-x86`). For broader glibc
  compatibility on Linux, build in `11.0-azurelinux3.0-aot`.

### A native toolchain to build

- **Cost:** the build machine needs a C toolchain, plus a NuGet download of the ILCompiler and the Native AOT runtime
  pack on the first publish (see [Build](#build)). In the [measured comparison](#measured-comparison), an AOT publish
  took 26.4 s (about the same as packing all 7 framework-dependent RID packages at 25.3 s, and ~7× a single-RID pack
  at 3.6 s).
- **When it applies:** to building only. People running the binary need neither the toolchain nor the .NET runtime;
  on Linux they still need ICU and OpenSSL (see [Build](#build)).

### Tool packaging is framework-dependent (not AOT)

- **Cost:** `dotnet pack` now produces RID-specific framework-dependent tool packages (`linux-x64`, `linux-arm64`,
  `osx-x64`, `osx-arm64`, `win-x64`, `win-arm64`, plus `any` fallback) from one machine, cutting the installed tool
  from ~735 MB to **97.7 MB** (only the host RID's tree-sitter natives). However, the tool still requires the .NET 11
  runtime and pays JIT startup (~364 ms vs 26.9 ms for a fake-provider one-shot).
- **When it applies:** until releases switch to AOT RID tool packages. In .NET 11 (`Microsoft.NET.PackTool.targets`),
  setting `PublishAot=true` alongside `<RuntimeIdentifiers>` (or `<ToolPackageRuntimeIdentifiers>`) is smoother than
  it was in .NET 10:
  - plain `dotnet pack` produces the TFM-agnostic pointer package (`tools/any/any/DotnetToolSettings.xml`) **plus**
    every RID AOT package the current host can build (the host RID on Linux; `win-x64` and `win-arm64` on Windows x64;
    `osx-x64` and `osx-arm64` on macOS);
  - `dotnet pack -r any` automatically turns `PublishAot` off for the framework-dependent fallback package;
  - a 3-OS CI matrix (Linux `azurelinux3.0-aot` x64 + arm64, macOS arm64, Windows x64) suffices to build all 6 native
    RID packages plus `any`, pushing the RID packages before the pointer package.

### Keeping the metadata up to date

- **Cost:** every newly serialized type needs a `[JsonSerializable]` entry in its component's `JsonSerializerContext`.
  Because every product call passes a compile-time generated `JsonTypeInfo<T>` property on its context singleton
  (rather than `options.GetTypeInfo<T>()`), forgetting an entry is a **compile error**, not a runtime failure.
- **When it applies:** to any change that adds a serialized wire, config, session or diagnostics type. Only MEAI's
  external `object?` boundary remains checked at run time (see [MEAI `object?` boundary](#meai-object-boundary)).

### Test JSON options

- **Cost:** the test host runs with reflection-based JSON off, like the product, so test-side reflection calls pass
  `TestJson.Options` (or `TestJson.Serialize` / `TestJson.ToElement`). Consolidating 26 CLI test files onto the typed
  `FakeChatSse` helper reduced `TestJson.Options` references to 135 calls across 76 test files. A reflection call
  without it throws `Reflection-based serialization has been disabled`.
- **When it applies:** when writing tests that serialize ad-hoc anonymous fixtures instead of typed records.

### TreeSitter warning

- **Cost:** TreeSitter.DotNet 1.3.0's `TreeSitter.Native.MarshalArrayItem<T>` raises IL3050 (`Marshal.SizeOf(Type)`)
  and IL2091 (`Marshal.PtrToStructure<T>`) at publish with `-p:TrimmerSingleWarn=false`; a default publish shows
  them as one IL2104 and one IL3053 summary for the assembly. The warnings are not suppressed, and the package is not
  edited. The publish succeeds with them. `tests/run-all.sh --aot` requires exactly this pair, so when a package
  bump or another RID changes it, the step fails and points here; update this section with the new set.
- **Why it is safe on 1.3.0:** IL inspection of `TreeSitter.dll` shows `MarshalArrayItem<T>` has only five callers
  (`Language.SupertypeSymbols`, `Language.GetSubtypeSymbols`, `QueryMatch..ctor`, `QueryPattern.ParsePredicateSteps`,
  and `RangeCollection.get_Item`), and every `T` passed to it (`ushort`, `TSQueryCapture`, `TSQueryPredicateStep`,
  `TSRange`) is a 100% blittable `SequentialLayout` struct requiring no runtime marshalling stub. `CodeParser.Parse`
  exercises `QueryMatch` and `QueryPattern` through `Symbols` and `Search`, and `CodeParsingTests` in
  `tests/e2e/harness/test_cli.py` verifies the repository file tree, `Symbols` directory outlining (including C#
  records/enums), and Python/C# syntax diagnostics in both the tool and the native binary on every
  `tests/run-all.sh --aot` run.
- **When it applies:** if a future TreeSitter.DotNet version introduces a non-blittable marshalled type.

### Debug symbols

- **Cost:** the publish writes the native debug symbols next to the binary: `CodeNinja.dbg` on Linux (98.6 MB here),
  a `CodeNinja.dSYM` folder on macOS and `CodeNinja.pdb` on Windows (neither built here). The binary does not need them
  to run, but debugging and reading crash dumps do.
- **When it applies:** when distributing. Ship the folder without them (97.4 MB here) and archive them per build. On
  Linux and macOS, `StripSymbols=false` keeps the symbols inside a larger binary instead.

### MEAI `object?` boundary

- **Cost:** CodeNinja's own types carry no free-form `object?` values (`Profile.Extras` is `Dictionary<string, JsonElement>?`,
  `HookContext.ToolInput` and `AskBrakeInput.ToolInput` are `JsonElement?`, `HookContext.ToolResponse` is `string?`,
  `DecisionLogEntry.Chosen` is `JsonElement?`, and `DecisionRequest.State` is `union DecisionState(JsonObject, string)`).
  The only `object?` slots come from `Microsoft.Extensions.AI` (`FunctionCallContent.Arguments`,
  `FunctionResultContent.Result`, `ChatMessage.AdditionalProperties`). Instead of silently stringifying unknown CLR
  types (the earlier `JsonFreeForm` / `serialization-fallback` machinery has been removed), `Utilities/MeaiJson`
  enforces strict JSON shapes:
  - in `ToolInvoker.Validate`, an argument with no JSON form does not run the tool and returns
    `error: invalid arguments for <tool>: argument '<name>' has no JSON form (<type>)`;
  - in `RepeatedCallGuard`, such a call never counts as a repeat;
  - in `ReplSubagents.ReadWriteScope`, a non-string-array `writeScope` is refused with
    `error: Agent writeScope must be an array of strings`;
  - a tool returning a non-JSON CLR object fails the tool call (`error: ...`);
  - in `SessionStore.AppendUnit`, accepted JSON-shaped CLR values (`Guid`, `DateTime`, `JsonNode`, `JsonDocument`,
    sequences, maps, etc.) are normalized to detached `JsonElement` values for reflection-free persistence, while
    unnormalized non-JSON CLR objects passed directly still throw `NotSupportedException` without corrupting the file;
  - in `TurnLoop.CommitRound` and `JsonLinesOutput` (`toolCall` / `CallNotExecuted`), rejected or unexecuted tool-call
    arguments preserve valid siblings in normalized JSON form and record non-JSON CLR values as a deterministic
    `{"$unsupportedType":"<type>"}` sentinel without invoking arbitrary `ToString()`, so the model receives the
    recoverable validation error, the exchange persists and replays cleanly, and both `toolCall` and `toolResult`
    events are emitted;
  - direct calls to `MeaiJson` strict methods, provider clients and `/context` throw `NotSupportedException` if handed
    an unnormalized non-JSON CLR object.
- **When it applies:** only to synthetic in-memory objects CodeNinja itself never produces (provider-parsed wire
  arguments are `JsonElement`, tool results are `string`, and `cn.origin` is `string`).

### Features the native binary was not run with

- **Cost:** the harness runs offline against `fake_provider.py` (Chat Completions) and covers CLI basics, code parsing
  (repo map and syntax check), planted-executable PATH isolation, stdio MCP servers, skills, hooks, a sub-agent, plan
  mode, resume, and `logging.file` (`OperatorLogTests`: `0700`/`0600` creation, `fcntl` file lock, `${VAR}` expansion,
  and entry parity with the tool). The `anthropic` protocol client was verified by hand on an earlier build (`bb6211e`).
  These features have not been executed in the native binary:
  - the `responses` protocol client;
  - the Jev HTTP client;
  - the `LSP` tool's language-server client;
  - HTTP MCP servers;
  - ChatGPT sign-in (`codeninja login chatgpt` and token refresh);
  - the external runners (`claude`, `agy`, `codex`, `opencode`);
  - interactive `claude` tmux panes and the `claude-relay` Unix domain socket server/client;
  - `tmux` panes (`tmux.enabled`, `tmux.statusPane`);
  - shared session chat (`SessionChat`, `ChatPost`/`ChatRead`), sub-agent questions (`RequestInput`/question panes)
    and `HerdrReporter`;
  - `--add-dir` / `/add-dir` and real `pwsh` execution.

  Their xunit tests run with reflection-based JSON off, which covers serialization metadata, but not trimming or
  native interop in a native binary. `tests/run-all.sh --aot` is opt-in, so a change can break the binary while
  `tests/run-all.sh` passes.
- **When it applies:** run `tests/run-all.sh --aot` for any change that touches serialization, native interop
  (P/Invoke, TreeSitter, process or socket handling), or package versions, and test any unverified feature above in
  the binary before relying on it.
