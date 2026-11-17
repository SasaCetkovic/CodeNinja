# Native AOT build (experimental)

CodeNinja ships as a framework-dependent .NET tool (`dotnet pack`, see [release.md](release.md)). On the
experimental `native-aot` branch, which is not merged into `master`, the same source also publishes as a Native AOT
binary: one self-contained executable per platform that needs no .NET runtime. The tool package's layout and the
release flow are unchanged, and AOT is chosen only at publish time. On this branch, though, the tool runs with the
native binary's JSON behaviour: reflection-based System.Text.Json is off in both (see [What changed](#what-changed)).
This page covers how to build the binary, what the code does differently so the binary works, what it costs and
gains measured on one machine, and every compromise found.

Only `linux-arm64` was built and verified (see [Measured comparison](#measured-comparison)). What this page says
about other platforms comes from the .NET documentation and was not tried.

## Build

```bash
dotnet publish src/CodeNinja -c Release --use-current-runtime -p:PublishAot=true -o out/aot
```

`--use-current-runtime` builds for the machine you build on. To name the platform instead, pass `-r <rid>` with a
runtime identifier (RID) of the build machine's OS (`linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64`,
`win-arm64`). The output folder holds:

- the binary, named after the assembly: `CodeNinja` on Linux and macOS, `CodeNinja.exe` on Windows. The tool's
  `codeninja` command name does not apply here; link or rename the binary to put it on `PATH` as `codeninja`;
- the tree-sitter native libraries of that RID (`libtree-sitter-*.so` on Linux, `.dylib` on macOS, `.dll` on Windows);
- `CodeIntel/`, the query licenses and provenance and the native-library notices that the tool package also carries;
- the native debug symbols: `CodeNinja.dbg` on Linux, a `CodeNinja.dSYM` folder on macOS, `CodeNinja.pdb` on Windows
  (see [Debug symbols](#debug-symbols)).

Keep these files in one folder. The binary loads the tree-sitter libraries from its own directory. At run time it
needs `git`, `bash` and `rg` >= 15, as the tool does ([Prerequisites](../README.md#prerequisites)), but no .NET
runtime. A Linux binary still loads two system libraries the .NET runtime also needs there:

- ICU (`libicu`), for globalization, since the project does not set `InvariantGlobalization`;
- OpenSSL (`libssl`), for every HTTPS request to a provider, Jev or an HTTP MCP server.

Building needs:

- the .NET 11 SDK. The first publish downloads the ILCompiler and Native AOT runtime packages from NuGet
  (`microsoft.dotnet.ilcompiler`, `runtime.<rid>.microsoft.dotnet.ilcompiler` and
  `microsoft.netcore.app.runtime.nativeaot.<rid>`, 11.0.0 here);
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
`profiles` and `profiles defaults` with both, each in fresh isolated folders of its own, and require the same exit code, stdout and stderr and
the same files, by relative path and contents, written under `HOME` and the XDG folders; `OperatorLogTests` runs its
`logging.file` one-shot with both and requires the same exit code and stdout and the same logged entries (level,
category and event, in order). With `--no-tool` there is no
tool to compare with, so nothing is compared (and nothing is skipped); the step says so. The tool step itself
fails unless the installed tool's `CodeNinja.runtimeconfig.json` sets
`System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault` to `false` (see [What changed](#what-changed)).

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
System.Text.Json. Its reflection-based serializer is disabled in a native binary, so about 70 product call sites
failed at run time. Before this branch, `prompt list` threw `Reflection-based serialization has been disabled`.

- **Analyzers in every build.** `src/CodeNinja/CodeNinja.csproj` sets `IsAotCompatible=true`, so the trim and AOT
  analyzers run in the normal build. Under the `-warnaserror` build of `tests/run-all.sh`, a call site the
  analyzers see needing reflection (IL2026, IL3050, IL2091), such as a serializer overload without metadata, is an
  error. They do not see a type missing from a context's metadata: `JsonOptionsExtensions.TypeInfo<T>()`
  (`options.GetTypeInfo(typeof(T))`) and the `object`-typed `JsonFreeForm` calls compile for any type, and an
  unregistered one fails only at run time. Where the type is fixed, a call names the generated property instead
  (for example `CommonJsonContext.Default.Int32` for the `codeninja config` defaults), which does not compile
  without the metadata. `PublishAot` is not set in the project, because it would change what `dotnet pack` produces
  (see [Tool packaging](#tool-packaging-is-not-converted)).
- **Reflection-based JSON off at run time.** The product and the test project set
  `JsonSerializerIsReflectionEnabledByDefault=false`. The framework-dependent tool and the xunit test host therefore
  have the native binary's JSON behaviour. This catches what the analyzers cannot see, such as a third-party library
  that serializes an `object` whose runtime type it has no metadata for. `ReflectionSwitchTests` checks the switch in
  the product's runtimeconfig, and the tool step of `tests/run-all.sh` in the installed tool's.
- **Source-generated metadata per component.** Each component declares a `JsonSerializerContext` for its own types,
  following the dependency rules of the architecture spine:
  - `Utilities/CommonJsonContext`: the BCL types every component serializes (primitives, strings and string lists,
    string-keyed dictionaries, `JsonElement` and `JsonNode`);
  - `Config/SettingsJsonContext`: the settings records, now combined with the BCL metadata instead of a reflection
    fallback;
  - `Hooks/HookJsonContext`: the hook stdin payload, whose free-form `tool_input` and `tool_response` members are now
    JSON nodes;
  - `Providers/ProvidersJsonContext`: the `provider` and `retry` diagnostics records;
  - `Search/SearchJsonContext`, `Agents/AgentsJsonContext` and `Skills/SkillsJsonContext`: the Jev decision states and
    the chosen values the `jev` diagnostics event logs.

  Session files keep using Microsoft.Extensions.AI's own source-generated metadata for `ChatMessage`
  (`AIJsonUtilities.DefaultOptions`); a message holding a value that metadata does not cover falls back (see
  [Free-form values](#free-form-values-of-an-unknown-type)). Options still decide naming and escaping. For example,
  `JsonText.Relaxed` now carries the BCL metadata, and `JsonText.RelaxedWith` and `DecisionJson.OptionsWith` add a
  component's own.
- **Free-form values.** Tool arguments and results, hook payload members, profile `extras` and diagnostics values are
  converted by `Utilities/JsonFreeForm`, which handles exactly these shapes as the serializer's default converters
  write them:
  - null, strings, booleans and numbers as they are, and a character as a one-character string;
  - JSON nodes and elements unchanged, and a `JsonDocument` as its root element;
  - a byte array as base64;
  - a non-generic `IDictionary` as an object keyed by each key's invariant text, and an
    `IDictionary<string, object?>` or `IReadOnlyDictionary<string, object?>` as an object with its keys as they are;
  - a `KeyValuePair<string, object?>` as `{"Key":…,"Value":…}`, the two names through the options' naming policy,
    so a `List<KeyValuePair<string, object?>>` is an array of such objects, as the serializer writes it;
  - any other sequence as an array, item by item;
  - an enum always as its number.

  Every other type goes through the metadata of the caller's options, then of the BCL context. The converters the
  caller's options add, and a polymorphic `$type` discriminator, therefore apply only there: MEAI's options write
  enums as strings when reflection is on, and a `List<AIContent>` is written item by item with each item's own
  metadata, without `$type`. No free-form value CodeNinja produces holds either. A type with no metadata is written
  as its text, in its place, so the rest of the value survives (see
  [Free-form values](#free-form-values-of-an-unknown-type)).
- **Diagnostics fields.** Each diagnostics event is a source-generated `[LoggerMessage]` method in
  `Config/DiagnosticEvents.cs`, logged through an `ILogger` the container injects; its template's placeholders are the
  fields, in the order they are written. Two providers in the container's one logger factory read the state with
  `DiagnosticState`, with no serializer: strings, numbers, booleans and JSON nodes are written as they are, by type,
  and anything else as its invariant text. `SessionLogProvider` (filter rule `Information`, the lowest diagnostics
  kind) writes a diagnostics event to the session log of the innermost `SessionLogContext` log scope, and
  `FileLogProvider` writes every entry its rules allow to the `logging.file` operator log, both with
  `Utf8JsonWriter`. Neither needs `Microsoft.Extensions.Logging.Configuration` or the configuration binder, whose
  binding is reflection-based: `Cli/CodeNinjaLogging.cs` turns `logging.logLevel` into `LoggerFilterOptions` rules
  for `FileLogProvider` in code, an `IConfigureOptions<LoggerFilterOptions>`, and an
  `IOptionsChangeTokenSource<LoggerFilterOptions>` makes the factory reload them when the settings are applied. A record that serializes itself, an `IDiagnosticFields` such as a Jev decision, a provider call, a
  hook run or MCP stderr, is the event's one parameter, `record`, which the fixed message text leaves out (`SYSLIB1015`
  is suppressed in the catalog only); it reaches the session log's context (`IDiagnosticsSink.Write`) as itself and
  writes the fields. The record overload has no default body, so every sink implements both and sees the record's type
  (the context keeps an `IOncePerLogFields` record, MCP stderr, once per server and log file); most forward
  `ToJsonObject()`. Field names are spelled by hand in the templates and the `JsonObject` initializers, so
  `DiagnosticsKeyTests` checks against camelCase, in the source, every placeholder of a `[LoggerMessage]` template
  and every key of a `JsonObject` initializer passed straight to `Write`, of a `DiagnosticsFields:` initializer and
  of a `ToJsonObject()` block body. A `JsonObject` built elsewhere and passed in later is not scanned.
- **Request bodies.** The Chat Completions body is built from dictionaries in place of anonymous objects and written
  by `JsonFreeForm.WriteTo` straight into the request bytes, with the writer's default escaping and no node tree in
  between, so a long transcript is not copied into nodes first. A `JsonArray.Add` call passes a `JsonNode`, because
  the generic `Add<T>` needs reflection.

None of this changes what CodeNinja writes. With the same scripted session (a repair retry, a `Write` with a syntax
error, a `Read`, hooks on four events, non-ASCII text and characters such as `<`, `&` and `'`) the baseline build
(`ee7846c`), the tool build of this branch and the native binary wrote identical provider request bodies,
`--output-format jsonl` stdout, session file, diagnostics log, hook stdin and stderr. Identical here means after
masking session ids and timestamps. The commands `profiles`, `prompt list`, `prompt show` and `mcp add`/`list`
produced identical stdout and wrote byte-identical settings files, prompt copies and `.written.json`.
`--version`, `--help`, `prompt list` and `profiles` printed the same output from the tool build and the native binary;
every `tests/run-all.sh --aot` run now checks that (see [Build](#build)).

## Measured comparison

Measured on 2026-10-18, at commit `66aef4d` (the product source of this branch's head when the table was taken; every
figure below was measured in that run, none is carried over from an earlier one), on one machine: an OrbStack Linux VM
(Ubuntu 26.04.1 LTS, kernel 7.2.9) on Apple silicon, `linux-arm64`, 11 vCPUs, 11 GiB RAM, .NET SDK 10.0.112, runtime
`Microsoft.NETCore.App` 10.0.12, ILCompiler 10.0.12, gcc 15.2.0. "Tool" is the package `tests/run-all.sh` packs and
installs into `e2e-out/tools`, started through its `codeninja` shim. "AOT" is the binary `tests/run-all.sh --aot`
publishes into `e2e-out/aot`. Sizes are in MB (10^6 bytes), memory in MiB.

The table predates the move to .NET 11: it was measured on the .NET SDK 10.0.112 and runtime 10.0.12 named above,
and has not been measured again since.

| | Tool | AOT |
| --- | --- | --- |
| Package or publish folder | `codeninja.0.1.0.nupkg`: 54.9 MB | publish folder: 171.6 MB, 92.8 MB without `CodeNinja.dbg` |
| Installed size | 735.2 MB (`e2e-out/tools/bin`), of which 616.9 MB is tree-sitter natives for 9 RIDs | the publish folder |
| .NET runtime needed | yes: `Microsoft.NETCore.App` 10.0.12 is 83.0 MB | no |
| Program | 24 managed assemblies, 7.2 MB, of which `CodeNinja.dll` is 2.0 MB | `CodeNinja` 24.0 MB, plus `CodeNinja.dbg` 78.8 MB |
| Tree-sitter natives | every RID: 616.9 MB | the host RID only: 28 libraries (27 grammars and `libtree-sitter.so`), 68.7 MB |
| Build time (median of 3, warm NuGet cache, fresh artifacts folder) | `dotnet pack`: 9.0 s | `dotnet publish -p:PublishAot=true`: 27.6 s |
| `--version`, median wall time of 21 runs | 52.8 ms | 9.0 ms |
| One-shot against the fake provider, median wall time of 21 runs | 326.7 ms | 26.3 ms |
| `--version`, peak RSS (median of 21) | 57.9 MiB | 37.6 MiB |
| One-shot against the fake provider, peak RSS (median of 21) | 116.7 MiB | 70.2 MiB |

How it was measured:

- The sizes are those of the files `tests/run-all.sh --aot` left in `e2e-out/` (the pack in `e2e-out/tools/nupkg`,
  the install in `e2e-out/tools/bin`, the publish in `e2e-out/aot/bin`), summed file by file; the assemblies are the
  `*.dll` files of the installed tool's `tools/net10.0/any` folder, the tool's natives its `runtimes` folder, and the
  runtime the SDK's `shared/Microsoft.NETCore.App/10.0.12` folder.
- The one-shot is `-p "Reply with OK"` with a profile pointing at the harness's `fake_provider.py`, scripted to
  answer `OK` to every request. It runs in a git repository with one Python file and an isolated `HOME`, XDG folders
  and `CODENINJA_PROJECT_ROOT`, one such root per command and pass. Each run does the startup checks (`git`, `bash`,
  `rg`), loads the settings, builds the repo map, sends one request and writes the session file.
- Each figure comes after two warm-up runs, from `python3 -I` timing every child process with `time.perf_counter`
  and reading its `ru_maxrss` from `os.wait4`; the table is the first pass, tool first.
- A second pass, AOT first, gave 52.0 ms and 328.2 ms for the tool and 9.0 ms and 26.0 ms for AOT, with peak RSS
  within 2 MiB of the first pass (57.8 and 116.4 MiB for the tool, 37.6 and 68.5 MiB for AOT).
- The build times, each with a fresh `--artifacts-path` and a warm NuGet cache, were 8.9, 9.0 and 10.5 s for the pack
  and 27.4, 27.6 and 28.8 s for the AOT publish (with `-p:TrimmerSingleWarn=false`, as `tests/run-all.sh --aot`
  publishes). The tool's `dotnet tool install` comes on top of its pack and is not included.
- Nothing was left unmeasured on this host: it has the SDK, the ILCompiler package and gcc, so every row was taken
  here. Only `linux-arm64` figures exist; no other RID was built.

One bounded live run of the native binary also worked, on the binary built at `d374264` on 2026-10-17:
`--profile fireworks/deepseek-v4.1-flash -p "Reply with OK"` with `FIREWORKS_API_KEY` returned `OK` with exit code 0
in 1.5 s. It was not repeated for this table, which uses the fake provider only.

## Compromises

### One build per platform, no cross-OS compile

- **Cost:** a native binary runs only on the OS and architecture it was built for. The SDK can cross-compile between
  x64 and arm64 when the toolchain for the other architecture is installed, but it cannot compile across operating
  systems. A Linux binary also needs the glibc version it was built against, or a newer one, so Linux binaries are
  built on the oldest distribution they must support.
- **When it applies:** to anyone who distributes binaries, which needs a build per RID on matching machines, CI
  runners or, for Linux, the `mcr.microsoft.com/dotnet/sdk:11.0-<distro>-aot` containers: pick the tag of the oldest
  distribution the binaries must support. 11.0 has AOT images for Alpine, Azure Linux 3.0 and 4.0, and Ubuntu 26.04
  (`resolute`), and none for Ubuntu 24.04. The tool package is one build for every platform with the .NET runtime.

### A native toolchain to build

- **Cost:** the build machine needs a C toolchain, plus a NuGet download of the ILCompiler and the Native AOT runtime
  pack on the first publish (see [Build](#build)). In the [measured comparison](#measured-comparison), taken before the
  move to .NET 11, a publish took about three times as long as a pack (27.6 s against 9.0 s).
- **When it applies:** to building only. People running the binary need neither the toolchain nor the .NET runtime;
  on Linux they still need ICU and OpenSSL (see [Build](#build)).

### Tool packaging is not converted

- **Cost:** the release stays the framework-dependent `dotnet pack` package ([release.md](release.md)), so `dotnet
  tool install` still installs the all-RID tool (735 MB in the [measured comparison](#measured-comparison), taken
  before the move to .NET 11) and needs the .NET runtime. None of the startup or size gains reach tool users.
- **When it applies:** until releases change. .NET 11 can ship native binaries as a tool through RID-specific tool
  packages. That would need:
  - `ToolPackageRuntimeIdentifiers` (for example `linux-x64;linux-arm64;osx-x64;osx-arm64;win-x64;win-arm64;any`)
    and `PublishAot=true` in the project;
  - `dotnet pack` once for the top-level pointer package;
  - `dotnet pack -r <rid>` on a machine of each RID's OS for its AOT package;
  - `dotnet pack -r any -p:PublishAot=false` for a framework-dependent fallback on other platforms;
  - every RID package pushed before the pointer package.

  Each RID package would carry only its own tree-sitter libraries. The release checklist, the README install section
  and a CI matrix across operating systems would change with it. With `PublishAot=true` in the project, a plain
  `dotnet pack` produces only the pointer package. That is why this branch does not set it.

### Keeping the metadata up to date

- **Cost:** every newly serialized type needs a `[JsonSerializable]` entry in its component's context and a call
  through that metadata. Free-form values go through `JsonFreeForm`, diagnostics fields are `[LoggerMessage]`
  parameters or an `IDiagnosticFields` record, and `JsonArray.Add` takes a `JsonNode`. A serializer call without
  metadata fails the `-warnaserror` build. A type missing from a context does not: `TypeInfo<T>()`, a `JsonFreeForm`
  call or a runtime type the analyzers cannot see compiles, and fails only at run time, where the affected test fails
  or the value falls back to its text, which the test host also turns into a failure (see
  [Free-form values](#free-form-values-of-an-unknown-type)). A call whose type is fixed can name the generated
  property (`CommonJsonContext.Default.Int32`), which the build does check.
- **When it applies:** to every change that serializes a new type, on this branch and in the tool build alike, since
  both run with reflection-based JSON off.

### Test JSON options

- **Cost:** the test host also runs with reflection-based JSON off, so every test-side `JsonSerializer` call passes
  `TestJson.Options` (reflection-based options; tests may use reflection). That meant about 146 calls in 66 test
  files. A call without it throws `Reflection-based serialization has been disabled`.
- **When it applies:** when writing tests.

### TreeSitter warning

- **Cost:** TreeSitter.DotNet 1.3.0's `TreeSitter.Native.MarshalArrayItem<T>` raises IL3050 (`Marshal.SizeOf(Type)`)
  and IL2091 (`Marshal.PtrToStructure<T>`) at publish with `-p:TrimmerSingleWarn=false`; a default publish shows
  them as one IL2104 and one IL3053 summary for the assembly. The warnings are not suppressed, and the package is not
  edited. The publish succeeds with them. `tests/run-all.sh --aot` requires exactly this pair, so when a package
  bump or another RID changes it, the step fails and points here; update this section with the new set.
- **Runtime result:** the native binary built the same repo map as the tool build for a project with Python and C#
  files. Its syntax check reported the same nodes for a broken `.py` file (`MISSING ())`) and a broken `.cs` file
  (`ERROR (ERROR)`), and the request bodies were byte-identical to the tool build's. No marshalling fault showed up. The
  harness's `CodeParsingTests` (`tests/e2e/harness/test_cli.py`) checks the repo map and both reports on every
  `tests/run-all.sh --aot` run, against the tool and the binary.
- **When it applies:** if a later TreeSitter.DotNet version, or another RID, reaches marshalling code the AOT
  compiler did not generate. The failure would surface as the syntax-check warning a parse failure already gives, and
  the harness would show it.

### Debug symbols

- **Cost:** the publish writes the native debug symbols next to the binary: `CodeNinja.dbg` on Linux (78.8 MB here),
  a `CodeNinja.dSYM` folder on macOS and `CodeNinja.pdb` on Windows (neither built here). The binary does not need them
  to run, but debugging and reading crash dumps do.
- **When it applies:** when distributing. Ship the folder without them (92.8 MB here) and archive them per build. On
  Linux and macOS, `StripSymbols=false` keeps the symbols inside a larger binary instead.

### Free-form values of an unknown type

- **Cost:** a free-form value whose runtime type has no metadata and no supported shape, such as an anonymous object
  or an arbitrary class, is no longer serialized through reflection:
  - in provider request bodies (tool results, call arguments, `extras`), a tool's result text, the jsonl `input`, the
    hook payload and `/context`, it is written as a JSON string of its text in its place, so a dictionary with one
    such value keeps its other entries;
  - in a session file, a message that holds one is written again with every `object`-typed value in it (its tool
    result, its call arguments and the additional properties of the message and of its contents) converted by
    `JsonFreeForm` with MEAI's options: a value the BCL metadata covers (a `Guid`, say) as its JSON, any other as its
    text, in its place. Every other member, and every message without such a value, is written byte for byte as
    before; the line is built in a buffer of its own, so a failed first attempt leaves nothing behind, and the turn
    goes on. One exception: a value with no metadata nested inside one MEAI has metadata for (an `AIContent` used as a
    tool result, say, whose additional properties hold one) is written by that metadata, so the retry fails too, and
    so does the turn;
  - the argument check against the tool's schema does not run the tool: the call's result is
    `error: invalid arguments for <tool>: argument '<name>' has no JSON form (<type>)`, because as its text the value
    could pass a `"string"` schema it does not meet;
  - the repeat check never counts such a call as a repeat: two values with the same text may differ, so each starts a
    new run;
  - an `Agent` call's `writeScope` with such an item is refused with `error: Agent writeScope must be an array of
    strings` (the argument check refuses it first in a session; this covers a direct call), as is one that is not an
    array or holds an item that is not a string;
  - the activity line writes such an argument as its text, and so does the `hook.askBrake` state for a value that is
    not a dictionary;
  - a `jev` event's `chosen` value of a type its decision point gives no metadata for is logged as its text. Every
    decision point states its `ChosenTypeInfo`, which is abstract: null for a string or boolean, else its
    component's metadata, so a new point cannot leave it out by accident.

  Each `JsonFreeForm` text fallback in a REPL or one-shot run (provider request bodies, a tool's result text, the
  session file, the jsonl `input`, the hook payload and `/context`) is logged as a `serialization-fallback` line in the
  session diagnostics log (`<sessionId>.log.jsonl`), `{"ts":…,"session":…,"kind":"serialization-fallback","type":"<full
  type name>"}`, once per type per session log in a run: a session resumed in a new process logs the type again. Only
  the run's own flow is observed (`JsonFreeForm.ObserveTextFallbacks`), so two REPLs in one process never log each
  other's types. A CodeNinja sub-agent runs in its parent's flow, so its fallbacks are logged in the parent session's
  log, not the child's. The activity line, the `hook.askBrake` state and a `jev` event's `chosen` value fall back
  through their own catches, not `JsonFreeForm`'s text fallback, so they are not logged.

  In the xunit host, a module initializer sets `JsonFreeForm.UnknownTypeObserved` (internal) to throw
  `TestJson.UnexpectedTextFallbackException`, naming the type, for any `JsonFreeForm` text fallback outside a
  `TestJson.ExpectTextFallback()` scope. The exception derives from neither `InvalidOperationException` nor
  `NotSupportedException`, which the product catches to fall back on its own, so no product catch swallows it: a
  test that reaches the fallback without meaning to fails, and the tests that pin it say so. The three fallbacks
  above that go through their own catches are not seen by it.
- **When it applies:** only to values CodeNinja itself never produces. Provider-parsed arguments are JSON elements,
  tool results are text, and settings values are JSON elements or primitives. The output comparison above found no
  difference. Four tests passed anonymous objects as such values: a tool result in three provider-client tests and a
  hook `ToolInput` in one `HookRunner` test. They now pass a dictionary, the shape the product produces, and their
  expected output is unchanged. These `JsonFreeForm` fallbacks have a test with a value of a type no metadata covers:
  a tool result in each protocol client, a Chat Completions call argument, the hook `tool_input` and `tool_response`,
  a tool's result text, `/context`, the jsonl `input` and the session file. Profile `extras` and the `responses` and
  `anthropic` call arguments (which go through the same `ProtocolClientSupport.ArgumentsJson` as Chat Completions)
  have none, and neither do the activity line, the `hook.askBrake` state and the `chosen` value.

### Features the native binary was not run with

- **Cost:** the output comparison, the harness and the live run all use the Chat Completions protocol. The harness
  also covers stdio MCP servers, skills, hooks, a sub-agent, plan mode and resume, and, since `OperatorLogTests`
  (`tests/e2e/harness/test_cli.py`), the operator log (`logging.file`, [Logging](../README.md#logging)): every
  `tests/run-all.sh --aot` run has the binary create the log's folder (`0700`) and file (`0600`), take the `fcntl`
  file lock, expand the path through the generated `${VAR}` regex and write the `provider` and `tool-call-finished`
  entries with the session id, and the same entries as the tool. The `anthropic` protocol client ran once, by hand
  (below). These never ran in the native binary:
  - the `responses` protocol client;
  - the Jev HTTP client;
  - the `LSP` tool's language-server client;
  - HTTP MCP servers;
  - ChatGPT sign-in (`codeninja login chatgpt` and token refresh);
  - the external `claude` and `agy` runners.

  On 2026-10-18 the binary built at `bb6211e` ran three bounded `claude-haiku-5-5` one-shots with
  `ANTHROPIC_API_KEY`, in a temporary git project with `HOME`, the XDG folders and `CODENINJA_PROJECT_ROOT` pointing
  into it, and `logging.file` at `Debug`. Each exited 0:
  - `-p "Read a.txt and tell me the word in it"`: one `Read` call and the word; the second request read 5929 of its
    6017 input tokens from the prompt cache.
  - a prompt asking the model to think about `calc.py` before reading it: one `Read` call, a one-sentence answer, and
    a signed `thinking` block in the session file.
  - `--resume -p "…" --output-format jsonl` of that session: the model thought (44 reasoning tokens), then called
    `Read`. The next request carried that signed `thinking` block back, and the API accepted it. The jsonl events
    were `start`, `usage`, `assistant` with `reasoning`, `toolCall`, `toolResult`, `usage`, `assistant` and `result`.
  - The operator log was `0600` and held all 6 `provider` entries, 3 `tool-call-finished`, 3 `session-log-bound` and
    3 `settings-file-loaded` entries, each in-session entry with its session id.

  This is not part of `tests/run-all.sh --aot`.

  Their xunit tests run with reflection-based JSON off, which covers serialization metadata, but not trimming or
  native interop in a native binary. `tests/run-all.sh --aot` is opt-in, so a change can break the binary while
  `tests/run-all.sh` passes.
- **When it applies:** run `tests/run-all.sh --aot` for any change that adds or changes serialization (a new
  serialized type, options or a JSON call), touches native interop (P/Invoke, TreeSitter, process or socket
  handling), or bumps or adds a package. Check one of the features above in the binary by hand before relying on it.
