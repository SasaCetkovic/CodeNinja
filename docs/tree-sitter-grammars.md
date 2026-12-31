# Tree-sitter grammars and queries

CodeNinja uses [TreeSitter.Managed 1.0.0](https://github.com/sensboston/TreeSitter.Managed/tree/d34a61e763ffafa550a699750001f70d1dc9b261) and 14 of its grammar packages. The [upstream manifest](https://github.com/sensboston/TreeSitter.Managed/blob/d34a61e763ffafa550a699750001f70d1dc9b261/UPSTREAM.md) pins the parser runtime port to tree-sitter 0.27.2 and the grammar revisions below. `CodeNinja.Grammars` adds Razor and Swift. The portable tool and Native AOT executable have the same 16 managed grammars. Neither loads native Tree-sitter libraries, probes optional grammar directories or downloads parsers at runtime.

| Language | Extensions / grammar | Pinned commit |
| --- | --- | --- |
| C# | `.cs` / `c-sharp` | `e3971fcb53bf5573a7e0d4ff6db46d2a77a4bf71` |
| Go | `.go` / `go` | `2346a3ab1bb3857b48b29d779a1ef9799a248cd7` |
| Python | `.py`, `.pyi` / `python` | `26855eabccb19c6abf499fbc5b8dc7cc9ab8bc64` |
| Rust | `.rs` / `rust` | `77a3747266f4d621d0757825e6b11edcbf991ca5` |
| TypeScript | `.ts`, `.mts`, `.cts` / `typescript`; `.tsx` / `tsx` | `75b3874edb2dc714fb1fd77a32013d0f8699989f` |
| JavaScript | `.js`, `.jsx`, `.mjs`, `.cjs` / `javascript` | `58404d8cf191d69f2674a8fd507bd5776f46cb11` |
| Bash | `.sh`, `.bash`, `.bashrc`, `.bash_profile`, `.bash_login`, `.bash_logout`, `.bash_aliases` / `bash` | `a06c2e4415e9bc0346c6b86d401879ffb44058f7` |
| C | `.c`, `.h` / `c` | `b780e47fc780ddc8da13afa35a3f4ed5c157823d` |
| C++ | `.cpp`, `.cc`, `.cxx`, `.c++`, `.hpp`, `.hh`, `.hxx`, `.h++`, `.ipp`, `.tpp`, `.inl`, `.ixx`, `.cppm` / `cpp` | `c009222808634c1014f82438d4883753516a2c24` |
| CSS | `.css` / `css` | `dda5cfc5722c429eaba1c910ca32c2c0c5bb1a3f` |
| HTML | `.html`, `.htm` / `html` | `73a3947324f6efddf9e17c0ea58d454843590cc0` |
| JSON | `.json` / `json` | `254c42a6476413b776221e03982ac8ae159eeb72` |
| Razor | `.razor`, `.cshtml` / `razor` | `fe46ce5ea7d844e53d59bc96f2175d33691c61c5` |
| Swift | `.swift` / `swift` | `db675450dcc1478ee128c96ecc61c13272431aab` |
| TOML | `.toml` / `toml` | `64b56832c2cffe41758f28e05c756a3a98d16f41` |

`LanguageRegistry.Default` matches extensions case-insensitively. `.h` and `.H` always select C, as do `.c` and `.C`; use `.hpp` or another C++ suffix for C++ headers. There is no content sniffing, shebang detection or fallback to another parser. `.sh` assumes Bash. `Symbols`, symbol-aware `Search` and post-edit syntax checks share these registrations. Only nonblank, single-line names are indexed. [LSP](lsp.md) support is independent.

## Generating Razor and Swift

These two grammars have no managed package at the pinned release. The [grammar project](../src/CodeNinja.Grammars/CodeNinja.Grammars.csproj) restores `TreeSitter.Managed.Generator` 1.0.0 with NuGet. Its [build target](../src/CodeNinja.Grammars/GenerateGrammars.targets) downloads the host's Tree-sitter CLI 0.27.3 release ZIP and the two pinned `src/grammar.json` files from GitHub. It checks SHA-256 before use. Build hosts: Linux (glibc), macOS and Windows on x64 or arm64. The CLI runs **only during source builds**. No Node.js, C compiler or installed CLI is needed for ordinary builds.

`tree-sitter generate --abi 15` converts the grammar data into `parser.c`. `ts2cs` converts the C tables and lexer into C#; the build never compiles or loads that C code. The Razor [external scanner](../src/CodeNinja.Grammars/RazorScanner.cs) is a C# port of [the pinned scanner](https://github.com/tris203/tree-sitter-razor/blob/fe46ce5ea7d844e53d59bc96f2175d33691c61c5/src/scanner.c). The Swift grammar has no external scanner. Its redundant grammar rules can produce generator advisories. Updating the scanner, CLI, grammar inputs or generator requires rechecking the queries and tests.

First builds are slower because they generate and compile about 24 MB of C# tables. Incremental builds reuse the generated sources under the project's intermediate output path. For offline source builds, populate the NuGet cache and `src/CodeNinja.Grammars/obj/inputs` on a connected build host of the same OS/architecture. The latter holds the verified CLI ZIP and two JSON files named by SHA-256. Set `-p:GrammarInputs=/absolute/path` to use a prefilled cache elsewhere. Remove a damaged cache entry before rebuilding. End users need none of these inputs.

## Queries and caveats

- Keep upstream `tags.scm` files verbatim under `src/CodeNinja/CodeIntel/Queries/` (TS/TSX use JavaScript's plus TypeScript's). Use `supplement.scm` for local additions: C# `record`, `struct`, `enum`, `delegate`; TS/TSX `type` aliases and `enum`; C/C++ macros, typedefs, unions and calls, plus C++ methods, namespaces, aliases and concepts.
- C/C++ function tags cover declarators, including prototypes, not bodies. Upstream calls structs `class` and enums `type`, and can tag some enum/union uses. The supplements skip empty object macros (often header guards). C++ qualified-name queries follow up to five scopes for method definitions and six for calls; a final template function consumes one step. More deeply nested declarators and dependent `::template` calls can be missed. Bash indexes functions, not assignments.
- HTML indexes element IDs and plain, single-line heading text. CSS indexes each single-line selector and keyframe animation name, not each property. JSON indexes nonblank, unescaped root-object keys only. TOML indexes tables, table arrays and keys as written, including dotted and quoted names. Values, comments and array elements do not get their own names.
- Razor indexes routes, named sections, injected properties, `@code`/`@functions` members and nested C# types. Its grammar can flag valid bare `@page`, HTML entities, doctypes and unclosed void tags. HTML and Razor may miss mismatched tag names. JSON allows comments and multiple top-level values. These diagnostics are advisory, not validation.
- The [abandoned Swift grammar](https://github.com/tree-sitter/tree-sitter-swift/tree/db675450dcc1478ee128c96ecc61c13272431aab) indexes types, functions, methods, properties and enum cases. It requires statement terminators (newline or `;`), lacks calls and can flag valid inheritance, conformance, generics and modern Swift syntax. Expect false positives and partial outlines.
- `CodeParser` rents independent parsers and uses a short-lived cursor per execution. It compiles immutable queries on first use. For bundled queries with references, the index compiles only patterns containing `@definition.`; full parsing separately includes references and diagnostics. Other registrations share one query. Syntax-only parsing never loads a query. `QueryMatch.SatisfiesTextPredicates` checks UTF-8 operands. Unknown directives (`strip!`, `select-adjacent!`) stay metadata with no text transforms.
- In bundled queries, start each top-level pattern with `(` or `[` in column zero and indent nested patterns. The contract test compares the index query against Tree-sitter's own pattern boundaries and capture metadata. Custom queries have no layout requirement.
- For clean C# and JSON trees, `LanguageRegistry` limits where definition patterns can start. C# visits declaration containers instead of scanning method bodies; JSON starts at the document root. The same queries still select names and ranges. Errors and C# conditional directives use unrestricted traversal. When updating a grammar or adding definitions, recheck the container list against `node-types.json` and compare with full-query captures.
- The index reads ordinary files into a pooled character buffer. Larger files and files that grow during reading are still parsed in full. Source offsets and columns are 0-based UTF-16 code units, end-exclusive. Tools present one-based lines.
- User syntax errors set `HasSyntaxErrors`; visible `ERROR` and `MISSING` nodes supply diagnostics. Error recovery can still yield definitions. Resource, grammar or query failures throw `CodeParserException`. Keep Tree-sitter types in `CodeIntel` and the grammar project.

## Licensing and provenance

- Each query folder has `provenance.json` with the managed runtime and grammar pins, byte lengths and SHA-256 of `tags.scm` components. Vendored queries include their source URLs and upstream MIT `LICENSE` files. Bash, CSS, HTML, JSON, Razor, Swift and TOML have no upstream tags at these commits. Their local queries mark `origin: CodeNinja` and use the repository MIT license, packaged as `CodeIntel/Queries/LICENSE`.
- `src/CodeNinja/CodeIntel/GrammarLicenses/` contains the managed runtime, tree-sitter, ICU and grammar notices. The pinned Swift grammar supplies the author and MIT license declaration in `package.json` instead of a license file. Keep the notices with both distributions.

## Reproduce verification

From the repo root (.NET 11 SDK, Python 3):

```sh
dotnet test CodeNinja.slnx --filter 'FullyQualifiedName~TreeSitterContractTests|FullyQualifiedName~CodeNinja.Tests.CodeIntel.|FullyQualifiedName~NamespaceDependencyTests'
tests/run-all.sh --aot
python3 docs/verify-tree-sitter-package.py e2e-out/tools/nupkg/codeninja.*.nupkg --test-missing-grammar
```

The verifier checks the single portable package's managed assemblies, dependency metadata, notices, embedded queries and supplements. It executes all 16 grammars in an isolated extraction and rejects missing grammar DLLs, dependency entries and supplements. For cross-platform runs use **Actions → Tree-sitter R5 contract → Run workflow** on Linux and macOS (x64/arm64) and Windows (x64). Local runs only verify the host platform.
