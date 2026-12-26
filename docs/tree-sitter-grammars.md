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

## Queries and caveats

- Keep upstream `tags.scm` files verbatim under `src/CodeNinja/CodeIntel/Queries/` (TS/TSX use JavaScript's plus TypeScript's).
- Local `supplement.scm` files append missing type declarations (`c-sharp/supplement.scm`: `record`, `struct`, `enum`, `delegate`; `typescript/supplement.scm`: TS/TSX `type` aliases, `enum`).
- Built-in predicates work; unknown directives (`strip!`, `select-adjacent!`) stay metadata with no match rejection or text transforms.
- Offsets and columns are 0-based UTF-16 code units, end-exclusive.
- User syntax errors set `HasSyntaxErrors`; resource, grammar, or query errors throw `CodeParserException`.
- Keep TreeSitter types inside `CodeIntel`. New languages in `LanguageRegistry.Default` need a `LanguageDefinition`, embedded tags query, and `LspServers` entry ([lsp.md](lsp.md)), enforced by tests.

## Licensing and provenance

- Each `src/CodeNinja/CodeIntel/Queries/` folder keeps its upstream MIT license and `provenance.json` (source URLs, commits, SHA-256).
- `src/CodeNinja/CodeIntel/NativeLicenses/` has notices and provenance for the binding, core library, and all bundled `TreeSitter.DotNet` grammars, including unused ones.
- The pinned Swift grammar has no license file; keep its `package.json` (MIT) verbatim as its notice.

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
- Packing produces the `codeninja` pointer, six single-RID packages (`linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, `win-x64`, `win-arm64`, each with only its own natives), and the multi-RID `any` fallback. The verifier checks natives, assemblies, embedded queries, and notices statically across all packages, then runs every grammar from isolated host-RID and `any` extractions.
- Local runs only test your host OS/arch. Manually run **Actions → Tree-sitter R5 contract → Run workflow** for `ubuntu-24.04`, `ubuntu-24.04-arm`, `macos-15-intel`, and `macos-15` ([GitHub-hosted runners](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)). Windows packages are checked statically; CodeNinja starts on native Windows, but Windows native execution isn't verified yet.

## Rebuilding native libraries

If prebuilt `TreeSitter.DotNet` natives break on a platform, build from source or fork:

1. Check out the pinned `mariusgreuel/tree-sitter-dotnet-bindings` commit with recursive submodules and follow its build steps for the failing RID.
2. Keep grammar commits and queries in sync (update both together if you fork).
3. Swap in the rebuilt natives/package, keep all notices, and re-verify on all four CI platforms.
