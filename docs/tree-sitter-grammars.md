# Tree-sitter grammar and query contract (R5)

CodeIntel uses TreeSitter.DotNet **1.3.0**, whose package repository revision is
[`8cae484bc033dac6e492ed15166877f3d784850f`](https://github.com/mariusgreuel/tree-sitter-dotnet-bindings/tree/8cae484bc033dac6e492ed15166877f3d784850f).
The binding revision's grammar submodules determine the queries; do not download
queries from current branches separately from the pinned grammars.

| Family | Grammar commit | Extensions / native grammar |
| --- | --- | --- |
| C# | `f05a2ca99d329de2e6c32f26a21c6169b2bfcbb7` | `.cs` / `c-sharp` |
| Go | `2346a3ab1bb3857b48b29d779a1ef9799a248cd7` | `.go` / `go` |
| Python | `26855eabccb19c6abf499fbc5b8dc7cc9ab8bc64` | `.py` / `python` |
| Rust | `261b20226c04ef601adbdf185a800512a5f66291` | `.rs` / `rust` |
| TypeScript | `75b3874edb2dc714fb1fd77a32013d0f8699989f` | `.ts` / `typescript`; `.tsx` / `tsx` |
| JavaScript | `58404d8cf191d69f2674a8fd507bd5776f46cb11` | `.js`, `.jsx`, `.mjs`, `.cjs` / `javascript` |

Every directory under `src/CodeNinja/CodeIntel/Queries` contains the upstream MIT
license and `provenance.json` with exact source URLs, full grammar commits,
SHA-256 hashes and byte lengths for each upstream component.
TypeScript's embedded `tags.scm` is the pinned JavaScript tags query, a newline,
then the pinned TypeScript tags query. TSX uses this same composed query.
CodeNinja keeps upstream `tags.scm` files verbatim and adds small CodeNinja-authored
`supplement.scm` queries where upstream tags omit common type declarations:
`c-sharp/supplement.scm` captures C# `record`, `struct`, `enum` and `delegate`
declarations, and `typescript/supplement.scm` (shared by TS and TSX) captures
TypeScript `type` aliases and `enum` declarations. `LanguageDefinition.LoadTagsQuery`
appends the supplement after a newline when present.
The native binding handles built-in predicates. Unknown directives, including
`strip!`, `select-adjacent!` and arbitrary extensions, remain metadata and do not
reject matches. Their text transformations are not applied.

`LanguageRegistry` routes extensions with case-insensitive data lookup. Adding a
language means supplying another `LanguageDefinition` and embedded tags query;
`CodeParser` stays unchanged. The seventh-language C fixture demonstrates this.
A language added to `LanguageRegistry.Default` also needs an `LspServers` entry
that serves its extensions (see [lsp.md](lsp.md)), since
`LspServersTests.EveryTreeSitterExtension_MapsToAServer` requires one for every
extension the default registry routes.
Native resources are scoped to one call and disposed before managed results are
returned. Identical captures are deduplicated; different capture kinds remain.
`@name` is paired with `@definition.*` / `@reference.*` within each match;
results carry the name range and captured definition/reference node range.
Offsets and columns count **UTF-16 code units**, lines and columns start at zero,
and range ends are exclusive. Malformed source sets `HasSyntaxErrors`; resource,
grammar and query failures throw `CodeParserException` naming the TreeSitter.DotNet contract, language,
platform, failure stage and fallback details.

## Reproduce verification

From the repository root with .NET 11 installed:

```sh
dotnet test CodeNinja.slnx --filter FullyQualifiedName~TreeSitterContractTests
dotnet test CodeNinja.slnx
P="$PWD/e2e-out/r5-package"; rm -rf "$P"   # gitignored; not /tmp: /tmp can be a small tmpfs and the nupkg is ~50 MB
dotnet pack src/CodeNinja/CodeNinja.csproj -c Release -o "$P"
V="$PWD/e2e-out/r5-tmp"; rm -rf "$V"; mkdir -p "$V"   # gitignored TMPDIR, must exist: the verifier unpacks the ~620 MB tools payload
TMPDIR="$V" python3 docs/verify-tree-sitter-package.py "$P/codeninja.0.1.0.nupkg" --test-missing-runtime-targets
git diff --check
```

The R5 test parses and executes tags for every supported native grammar, including
TSX and JSX, and asserts meaningful definition/reference names. Architecture
checks inspect product signatures and IL, permitting TreeSitter types only in
CodeIntel. Scanner regression tests include both signature and body references.

`.github/workflows/tree-sitter-contract.yml` runs R5 on Linux x64/arm64 and macOS
x64/arm64. The explicit runners are `ubuntu-24.04`, `ubuntu-24.04-arm`,
`macos-15-intel` and `macos-15`, matching the
[GitHub hosted runner reference](https://docs.github.com/en/actions/reference/runners/github-hosted-runners).
The workflow matrix verifies all four target platforms on GitHub Actions;
local native execution tests only the host platform.
CodeNinja also starts on native Windows, but native execution on Windows runners
is not part of the verified tree-sitter contract yet.
Each matrix job packs the RID-specific tool packages (`codeninja.0.1.0.nupkg` pointer, `codeninja.<rid>.0.1.0.nupkg`
for each RID, and `codeninja.any.0.1.0.nupkg`) and derives the pointer and sibling IDs and version from package
metadata (`.nuspec` and `DotnetToolSettings.xml`). The verifier statically inspects the pointer, all six advertised
RID packages (`linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, `win-x64`, `win-arm64`) and the `any` fallback for
the core and seven native grammar libraries (`libtree-sitter*.so`, `libtree-sitter*.dylib`, and `tree-sitter*.dll`
on Windows), managed assemblies, and license/provenance notices, and statically reads the PE/CLR metadata of
`CodeNinja.dll` inside every advertised RID package and `any` (without loading or executing foreign native binaries)
to verify all six upstream embedded `tags.scm` queries and both `supplement.scm` queries byte-for-byte. On the four
verified Linux and macOS platforms, the verifier also executes all supported grammars and supplement queries from
isolated extractions of both the host RID package and the `any` fallback using their packaged dependency and runtime
configuration. Negative checks reject removed native runtime metadata (while native files remain present) and a
missing embedded supplement query in a non-host RID assembly.
Each RID package carries only its own native libraries; `any` retains the dependency's multi-RID layout.

The binding also distributes additional grammars. Their pinned notices, plus
the binding and core notices, are retained in `CodeIntel/NativeLicenses` with
source provenance. The pinned Swift source has no standalone license file;
its original `package.json` declares MIT and is retained verbatim as its notice.

## Contract failure fallback

**R5 fallback: build natives from the binding repository or fork it.** Check out
`mariusgreuel/tree-sitter-dotnet-bindings` at
`8cae484bc033dac6e492ed15166877f3d784850f`, initialize its submodules recursively,
and use that revision's native build instructions for the failing RID. Keep the
same grammar commits and query files, or deliberately update both together in a
fork. Replace the native assets or package with the reproducible build, preserve
all notices, and rerun R5 and package inspection on the four platforms. Syntax
errors in user source do not indicate a binding contract failure.
