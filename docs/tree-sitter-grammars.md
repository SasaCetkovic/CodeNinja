# Tree-sitter grammars and queries

CodeNinja uses `TreeSitter.DotNet` 1.3.0 ([`mariusgreuel/tree-sitter-dotnet-bindings@8cae484bc033dac6e492ed15166877f3d784850f`](https://github.com/mariusgreuel/tree-sitter-dotnet-bindings/tree/8cae484bc033dac6e492ed15166877f3d784850f)). Pin queries to that commit's grammar submodules; don't pull `tags.scm` separately from upstream.

| Language | Extensions / grammar | Pinned commit |
| --- | --- | --- |
| C# | `.cs` / `c-sharp` | `f05a2ca99d329de2e6c32f26a21c6169b2bfcbb7` |
| Go | `.go` / `go` | `2346a3ab1bb3857b48b29d779a1ef9799a248cd7` |
| Python | `.py` / `python` | `26855eabccb19c6abf499fbc5b8dc7cc9ab8bc64` |
| Rust | `.rs` / `rust` | `261b20226c04ef601adbdf185a800512a5f66291` |
| TypeScript | `.ts` / `typescript`; `.tsx` / `tsx` | `75b3874edb2dc714fb1fd77a32013d0f8699989f` |
| JavaScript | `.js`, `.jsx`, `.mjs`, `.cjs` / `javascript` | `58404d8cf191d69f2674a8fd507bd5776f46cb11` |
| Bash | `.sh`, `.bash`, `.bashrc`, `.bash_profile`, `.bash_login`, `.bash_logout`, `.bash_aliases` / `bash` | `a06c2e4415e9bc0346c6b86d401879ffb44058f7` |
| C | `.c`, `.h` / `c` | `ae19b676b13bdcc13b7665397e6d9b14975473dd` |
| C++ | `.cpp`, `.cc`, `.cxx`, `.c++`, `.hpp`, `.hh`, `.hxx`, `.h++`, `.ipp`, `.tpp`, `.inl`, `.ixx`, `.cppm` / `cpp` | `12bd6f7e96080d2e70ec51d4068f2f66120dde35` |
| CSS | `.css` / `css` | `dda5cfc5722c429eaba1c910ca32c2c0c5bb1a3f` |
| HTML | `.html`, `.htm` / `html` | `73a3947324f6efddf9e17c0ea58d454843590cc0` |
| JSON | `.json` / `json` | `001c28d7a29832b06b0e831ec77845553c89b56d` |
| Razor | `.razor`, `.cshtml` / `razor` | `fe46ce5ea7d844e53d59bc96f2175d33691c61c5` |
| Swift (optional rebuild only) | `.swift` / `swift` | `db675450dcc1478ee128c96ecc61c13272431aab` |
| TOML (bundled on Windows only) | `.toml` / `toml` | `342d9be207c2dba869b9967124c679b5e6fd0ebe` |

`LanguageRegistry.Default` matches extensions case-insensitively. `.h` and `.H` always select C, as do `.c` and `.C`; use `.hpp` or another C++ suffix for C++ headers. There is no content sniffing, shebang detection or fallback to another parser. `.sh` assumes Bash. `Symbols`, symbol-aware `Search` and post-edit syntax checks share these registrations. Only nonblank, single-line names are indexed. [LSP](lsp.md) support is independent.

## Queries and caveats

- Keep upstream `tags.scm` files verbatim under `src/CodeNinja/CodeIntel/Queries/` (TS/TSX use JavaScript's plus TypeScript's). Use `supplement.scm` for local additions: C# `record`, `struct`, `enum`, `delegate`; TS/TSX `type` aliases and `enum`; C/C++ macros, typedefs, unions and calls, plus C++ methods, namespaces, aliases and concepts.
- C/C++ function tags cover declarators, including prototypes, not bodies. Upstream calls structs `class` and enums `type`, and can tag some enum/union uses. The supplements skip empty object macros (often header guards). C++ qualified-name queries follow up to five scopes for method definitions and six for calls; a final template function consumes one step. More deeply nested declarators and dependent `::template` calls can be missed. Bash indexes functions, not assignments.
- HTML indexes element IDs and plain, single-line heading text. CSS indexes each single-line selector and keyframe animation name, not each property. JSON indexes nonblank, unescaped root-object keys only. TOML indexes tables, table arrays and keys as written, including dotted and quoted names. Values, comments and array elements do not get their own names.
- Razor indexes routes, named sections, injected properties, `@code`/`@functions` members and nested C# types. Its grammar can flag valid bare `@page`, HTML entities, doctypes and unclosed void tags. HTML and Razor may miss mismatched tag names. JSON allows comments and multiple top-level values. These diagnostics are advisory, not validation.
- The [abandoned Swift grammar](https://github.com/tree-sitter/tree-sitter-swift/tree/db675450dcc1478ee128c96ecc61c13272431aab) indexes types, functions, methods, properties and enum cases. It requires statement terminators (newline or `;`), lacks calls and can flag valid inheritance, conformance, generics and modern Swift syntax. Expect false positives and partial outlines.
- Built-in predicates filter matches; unknown directives (`strip!`, `select-adjacent!`) stay metadata with no text transforms. Offsets and columns are 0-based UTF-16 code units, end-exclusive. Tools present one-based lines.
- User syntax errors set `HasSyntaxErrors`; visible `ERROR` and `MISSING` nodes supply diagnostics. Error recovery can still yield definitions. Resource, grammar or query failures throw `CodeParserException`. Keep TreeSitter types inside `CodeIntel`.

## Licensing and provenance

- Each query folder has `provenance.json` with the binding and grammar pins, byte lengths and SHA-256 of `tags.scm` components. Vendored queries include their source URLs and upstream MIT `LICENSE` files. Bash, CSS, HTML, JSON, Razor, Swift and TOML have no upstream tags at these commits. Their local queries mark `origin: CodeNinja` and use the repository MIT license, packaged as `CodeIntel/Queries/LICENSE`.
- `src/CodeNinja/CodeIntel/NativeLicenses/` has notices and provenance for the binding, core library, and all bundled `TreeSitter.DotNet` grammars, including unused ones.
- The pinned Swift grammar has no license file; keep its `package.json` (MIT) verbatim as its notice.

## Optional grammar builds

Inspect the `TreeSitter.DotNet` 1.3.0 NuGet `runtimes/<rid>/native` directories, not just the binding's submodules or license list. Only Windows has `tree-sitter-toml.dll` (ABI 13) and `tree-sitter-swift.dll` (ABI 10). The [pinned core](https://github.com/tree-sitter/tree-sitter/blob/cd4b6e2ef996d4baca12caadb78dffc8b55bc869/lib/include/tree_sitter/api.h) accepts ABI 13–15. **No stock package has a usable Swift parser.** Recompiling the old `parser.c` is not enough: regenerate it from the pinned `src/grammar.json` first.

For Swift on any platform and TOML outside Windows, CodeNinja looks only in `CodeIntel/Grammars` under the application base directory (beside `CodeNinja.dll` or the Native AOT executable). Install only trusted native code there. CodeNinja loads the absolute path and never retries a failed load by library name. The registry checks parser and query compatibility once, at startup. Missing or incompatible optional libraries leave the extension unsupported: no outline or syntax feedback, but text search still works. CodeNinja never downloads or builds grammars at runtime.

To exercise both optional grammars on macOS/Linux, set `SWIFT` and `TOML` to absolute paths of the [Swift](https://github.com/tree-sitter/tree-sitter-swift/tree/db675450dcc1478ee128c96ecc61c13272431aab) and [TOML](https://github.com/tree-sitter/tree-sitter-toml/tree/342d9be207c2dba869b9967124c679b5e6fd0ebe) checkouts at the commits above. From the CodeNinja root, with the Tree-sitter CLI (tested with 0.27.3) and a C compiler:

```sh
OUT="$PWD/e2e-out/optional-tests"
dotnet build tests/CodeNinja.Tests/CodeNinja.Tests.csproj -o "$OUT"
D="$OUT/CodeIntel/Grammars"; mkdir -p "$D"
case $(uname -s) in
  Darwin) link=-dynamiclib; suffix=dylib ;;
  Linux)  link=-shared; suffix=so ;;
esac
GEN="$PWD/e2e-out/swift-abi14"
(cd "$SWIFT" && tree-sitter generate --abi 14 -o "$GEN" src/grammar.json)
cc "$link" -fPIC -I"$GEN" "$GEN/parser.c" -o "$D/libtree-sitter-swift.$suffix"
cc "$link" -fPIC -I"$TOML/src" "$TOML/src/parser.c" "$TOML/src/scanner.c" -o "$D/libtree-sitter-toml.$suffix"
dotnet test "$OUT/CodeNinja.Tests.dll" --filter 'FullyQualifiedName~CodeIntel|FullyQualifiedName~TreeSitterContractTests|FullyQualifiedName~SyntaxFeedbackTests|FullyQualifiedName~SymbolsToolTests'
```

To enable these in a particular install, copy the resulting host libraries to its `CodeIntel/Grammars` directory and restart. On Windows, build the regenerated Swift parser as `tree-sitter-swift.dll` exporting `tree_sitter_swift` and place it in that subdirectory; do not overwrite any packaged DLL. TOML uses the Windows package directly.

## Reproduce verification

From the repo root (.NET 11 SDK, Python 3):

```sh
dotnet test CodeNinja.slnx --filter FullyQualifiedName~TreeSitterContractTests
dotnet test CodeNinja.slnx
P="$PWD/e2e-out/r5-package"; rm -rf "$P"
dotnet pack src/CodeNinja/CodeNinja.csproj -c Release -o "$P"
V="$PWD/e2e-out/r5-tmp"; rm -rf "$V"; mkdir -p "$V"
version=$(dotnet msbuild src/CodeNinja/CodeNinja.csproj -getProperty:PackageVersion)
TMPDIR="$V" python3 docs/verify-tree-sitter-package.py "$P/codeninja.$version.nupkg" --test-missing-runtime-targets
```

- Keep `P` and `TMPDIR` in gitignored `e2e-out/`, not `/tmp` (>50 MB packed, ~620 MB unpacked; `/tmp` is often a small tmpfs). Create `TMPDIR` first or Python falls back to `/tmp`.
- Packing produces the `codeninja` pointer, six single-RID packages (`linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, `win-x64`, `win-arm64`, each with only its own natives), and the multi-RID `any` fallback. The verifier checks native assets, dependency metadata, assemblies, embedded queries (including optional ones) and notices statically across all packages. Isolated host-RID and `any` probes check the stock registrations, tags and diagnostics; optional builds are tested separately as above.
- Local runs only test your host OS/arch. Manually run **Actions → Tree-sitter R5 contract → Run workflow** for `ubuntu-24.04`, `ubuntu-24.04-arm`, `macos-15-intel`, and `macos-15` ([GitHub-hosted runners](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)). Windows packages are checked statically; CodeNinja starts on native Windows, but Windows native execution isn't verified yet.

## Rebuilding native libraries

If prebuilt `TreeSitter.DotNet` natives break on a platform, build from source or fork:

1. Check out the pinned `mariusgreuel/tree-sitter-dotnet-bindings` commit with recursive submodules and follow its build steps for the failing RID.
2. Keep grammar commits and queries in sync (update both together if you fork).
3. Swap in the rebuilt natives/package, keep all notices, and re-verify on all four CI platforms.
