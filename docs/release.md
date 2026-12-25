# Release checklist

`codeninja` is not on nuget.org yet, so [README.md](../README.md#installation) currently covers installing from a local pack. Publishing is manual (there is no release workflow).

## 1. Choose a license and add `LICENSE`

Pick a license with an SPDX identifier (required by `PackageLicenseExpression` in step 2) and add it as `LICENSE` at the repo root.

Keep the bundled tree-sitter notices in `src/CodeNinja/CodeIntel/Queries/` and `src/CodeNinja/CodeIntel/NativeLicenses/` (see [tree-sitter-grammars.md](tree-sitter-grammars.md)).

The tool packages also bundle NuGet dependency DLLs without their license files:

- MIT: `Microsoft.Extensions.AI`, `Microsoft.Extensions.AI.Abstractions`, `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Logging`, `System.CommandLine`, `System.Numerics.Tensors`, `TreeSitter.DotNet`, `YamlDotNet`, `Humanizer`
- Apache-2.0: `ModelContextProtocol`
- Open Source Maintenance Fee EULA (`OSMFEULA.txt`): `JsonSchema.Net` 9.7.0, `JsonPointer.Net` 7.1.0, `Json.More.Net` 3.1.0 (MIT source, but binaries require a fee for revenue-generating users with US$10,000+ annual gross revenue)

Check your chosen license and distribution against these terms and ship any notices they require.

## 2. Set package metadata

In `src/CodeNinja/CodeNinja.csproj`, set `Authors`, `RepositoryUrl`, and `PackageLicenseExpression`.

## 3. Claim the `codeninja` package family

`dotnet pack` produces 8 packages: the `codeninja` pointer package and 7 RID siblings (`codeninja.<rid>` and `codeninja.any`).

Right before releasing, confirm all 8 IDs are free on nuget.org (`flat=404` and `hits=0` on every line):

```bash
for id in codeninja codeninja.linux-x64 codeninja.linux-arm64 codeninja.osx-x64 codeninja.osx-arm64 codeninja.win-x64 codeninja.win-arm64 codeninja.any; do
  flat="$(curl -s -o /dev/null -w '%{http_code}' "https://api.nuget.org/v3-flatcontainer/$id/index.json")"
  hits="$(curl -s "https://azuresearch-usnc.nuget.org/query?q=packageid:$id&prerelease=true" | jq -r '.totalHits')"
  printf '%-24s flat=%s hits=%s\n' "$id" "$flat" "$hits"
done
```

If any ID is taken, pick another `PackageId` first and update this checklist and the README install commands.

Pick the nuget.org account (personal or organization) that will own all 8 packages; the first push claims each ID. Create API key(s) with **Push new packages and package versions** scope:

- One key scoped to `codeninja*` (`NUGET_API_KEY`), or
- Two tighter keys: `codeninja.*` for the 7 siblings (`NUGET_SIBLINGS_API_KEY`) and `codeninja` for the pointer (`NUGET_POINTER_API_KEY`).

A key scoped only to `codeninja` cannot push the sibling packages.

## 4. Update `README.md` before packing

`README.md` is packed into the `.nupkg` and shown on nuget.org. Make `dotnet tool install -g codeninja` the primary install, keep the local pack as the from-source option, and remove the "not published yet" and unclaimed-ID notes.

Commit this change and pack from a clean working tree so the nuspec records `<repository commit>`. If step 5 fails, revert or drop that commit.

## 5. Pack, verify, and push

From the repo root, run the full test suite, pack the release, and verify the packages (replace `0.1.0` if `Version` in the csproj changes):

```bash
tests/run-all.sh
rm -rf nupkg
dotnet pack src/CodeNinja -c Release -o ./nupkg
V="$PWD/e2e-out/r5-tmp"; rm -rf "$V"; mkdir -p "$V"
TMPDIR="$V" python3 docs/verify-tree-sitter-package.py nupkg/codeninja.0.1.0.nupkg --test-missing-runtime-targets
unzip -p nupkg/codeninja.0.1.0.nupkg codeninja.nuspec
```

The verifier unpacks ~620 MB under `TMPDIR` (needs ~700 MB free); `TMPDIR` must already exist, or Python's `tempfile` silently falls back to `/tmp` (which may be a small tmpfs). Confirm the nuspec has your `<authors>`, `<license type="expression">`, a `url` on `<repository>`, and `<readme>README.md</readme>`.

Check everything before pushing: nuget.org rejects duplicate ID+version pairs, and pushed versions cannot be deleted (only unlisted). For any later fix, bump `Version` in `src/CodeNinja/CodeNinja.csproj` and update every `0.1.0` listed by `git grep -nF 0.1.0` (CI workflow, docs, `tests/run-all.sh`, `README.md`, and this file).

Push all 7 sibling packages before the pointer package. **Do not push `codeninja.0.1.0.nupkg` if any sibling push fails**, or you will leave an undeletable pointer referencing missing packages:

```bash
(
  set -euo pipefail
  for rid in linux-x64 linux-arm64 osx-x64 osx-arm64 win-x64 win-arm64 any; do
    dotnet nuget push "nupkg/codeninja.$rid.0.1.0.nupkg" --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json
  done
  dotnet nuget push nupkg/codeninja.0.1.0.nupkg --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json
)
```

With two keys, use `"$NUGET_SIBLINGS_API_KEY"` in the loop and `"$NUGET_POINTER_API_KEY"` for the pointer. If a sibling push fails partway through, fix it and confirm all 7 siblings are published before pushing `codeninja.0.1.0.nupkg`.

Wait a few minutes for nuget.org validation and indexing, then test a clean install:

```bash
rm -rf nuget-check
dotnet tool install codeninja --tool-path ./nuget-check --source https://api.nuget.org/v3/index.json --no-http-cache
./nuget-check/codeninja --version
```

Once verified, update this file's opening paragraph to say the package is published.
