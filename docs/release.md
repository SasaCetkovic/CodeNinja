# Release checklist

The `codeninja` package is not published on nuget.org. The NuGet publish was descoped from Epic 8 on 2026-10-03 and
moved to this separate release step. The steps are manual and owned by the release maintainer; there is no publish
workflow. Until the package is published, the [README](../README.md#installation) installs the tool from a local pack.

## 1. Choose a license and add `LICENSE`

Choose the project license, one with an SPDX identifier (step 2's `PackageLicenseExpression` accepts only an SPDX
expression), and add its text as `LICENSE` at the repository root (`.gitignore` already un-ignores it).

The package also redistributes third-party notices that must remain inside it: the upstream license and `provenance.json`
of each tags query in `src/CodeNinja/CodeIntel/Queries/`, and the tree-sitter binding, core and grammar notices in
`src/CodeNinja/CodeIntel/NativeLicenses/` (see [tree-sitter-grammars.md](tree-sitter-grammars.md)). Each RID-specific
tool package (`codeninja.<rid>`) packs them under `tools/net11.0/<rid>/CodeIntel/`, and `codeninja.any` under
`tools/net11.0/any/CodeIntel/`.

Each RID package also bundles its NuGet dependencies' assemblies under `tools/net11.0/<rid>/` (and `any` under
`tools/net11.0/any/`), with none of their license files:
Microsoft.Extensions.AI, Microsoft.Extensions.AI.Abstractions, Microsoft.Extensions.DependencyInjection and
Microsoft.Extensions.Logging (the .NET 11 shared framework supplies the other Microsoft.Extensions.* assemblies),
System.CommandLine, System.Numerics.Tensors, TreeSitter.DotNet, YamlDotNet and Humanizer (MIT); ModelContextProtocol
(Apache-2.0); and JsonSchema.Net 9.7.0, JsonPointer.Net 7.1.0 and Json.More.Net 3.1.0, whose package license is the Open
Source Maintenance Fee EULA (`OSMFEULA.txt` in each package; the source is MIT, but the binary release carries a fee for
revenue-generating users with annual gross revenue of US$10,000 or more). Check the chosen license and the distribution
against these terms, and ship the notices they require.

## 2. Set the package metadata

In `src/CodeNinja/CodeNinja.csproj`, set `Authors`, `RepositoryUrl` and `PackageLicenseExpression` (the SPDX
expression of the license chosen in step 1). None of these is currently set; with `Authors` unset, pack writes
`<authors>CodeNinja</authors>`.

## 3. Claim the `codeninja` package family

`dotnet pack` publishes eight related NuGet IDs: the pointer package `codeninja` and its seven sibling RID packages
(`codeninja.linux-x64`, `codeninja.linux-arm64`, `codeninja.osx-x64`, `codeninja.osx-arm64`, `codeninja.win-x64`,
`codeninja.win-arm64`, and `codeninja.any`). Check availability and plan key scope for the full package family before
packing:

- Check that **every** ID in the family is free on nuget.org: for each ID,
  `https://api.nuget.org/v3-flatcontainer/<id>/index.json` must return HTTP 404 and
  `https://azuresearch-usnc.nuget.org/query?q=packageid:<id>&prerelease=true` must return `"totalHits":0` (`codeninja`
  itself was last checked 2026-10-03; re-check all eight IDs right before releasing):

  ```bash
  for id in codeninja codeninja.linux-x64 codeninja.linux-arm64 codeninja.osx-x64 codeninja.osx-arm64 codeninja.win-x64 codeninja.win-arm64 codeninja.any; do
    flat="$(curl -s -o /dev/null -w '%{http_code}' "https://api.nuget.org/v3-flatcontainer/$id/index.json")"
    hits="$(curl -s "https://azuresearch-usnc.nuget.org/query?q=packageid:$id&prerelease=true" | jq -r '.totalHits')"
    printf '%-24s flat=%s hits=%s\n' "$id" "$flat" "$hits"
  done
  ```

  If **any** of the eight IDs is already taken, choose another `PackageId` first and use it (along with its seven
  `<PackageId>.<rid>` sibling IDs) throughout this checklist and in the README install commands.
- Choose the nuget.org account (personal or organization) that will own the whole package family.
- On that account, create API key(s) with the **Push new packages and package versions** scope covering the full family:
  - either one key scoped to the glob pattern `codeninja*` (which matches `codeninja` and all seven `codeninja.<rid>`
    IDs), or
  - two tighter keys: one scoped to `codeninja.*` for the seven sibling packages (`NUGET_SIBLINGS_API_KEY`) and one
    scoped to `codeninja` for the pointer package (`NUGET_POINTER_API_KEY`).
  A key limited to `codeninja` alone cannot push any of the seven sibling packages.
- There is no separate registration: the first push in step 5 registers each pushed ID in the package family to the
  owning account.

## 4. Restore the registry install in the README

`README.md` is packed as the package readme (`PackageReadmeFile`), and nuget.org shows the copy inside the pushed
package. Before packing, make `dotnet tool install -g codeninja` the README's primary install, keep the local pack as
the from-source install, and drop the "not published yet" sentence and the unclaimed-ID paragraph. Commit this change
and pack from that commit with a clean working tree, since the nuspec's `<repository commit>` names the commit packed.
If the push in step 5 fails, do not land that commit, or revert it.

## 5. Pack, verify and push

From the repository root, run the tests, pack the release and check the package:

```bash
tests/run-all.sh
rm -rf nupkg
dotnet pack src/CodeNinja -c Release -o ./nupkg
V="$PWD/e2e-out/r5-tmp"; rm -rf "$V"; mkdir -p "$V"   # gitignored TMPDIR, must exist: the check unpacks ~620 MB
TMPDIR="$V" python3 docs/verify-tree-sitter-package.py nupkg/codeninja.0.1.0.nupkg --test-missing-runtime-targets
unzip -p nupkg/codeninja.0.1.0.nupkg codeninja.nuspec
```

The file name carries `Version` from the csproj (0.1.0 today). `dotnet pack` produces the top-level pointer package
`codeninja.0.1.0.nupkg`, six platform-specific packages (`codeninja.{linux-x64,linux-arm64,osx-x64,osx-arm64,win-x64,win-arm64}.0.1.0.nupkg`,
each ~9–11 MB) and the `codeninja.any.0.1.0.nupkg` fallback (~56 MB). The package check unpacks the RID packages and
the ~620 MB `any` payload under `TMPDIR`, so the block points it at the gitignored `e2e-out/r5-tmp` instead of `/tmp`,
which can be a small tmpfs; that folder needs about 700 MB free. `TMPDIR` must name a folder that already exists,
because Python's `tempfile` silently falls back to `/tmp` when it does not. The nuspec must show `<authors>` with the
chosen value, `<license type="expression">` with the chosen license, a `url` on `<repository>`, and
`<readme>README.md</readme>`.

nuget.org never accepts the same ID and version twice, and a pushed version cannot be deleted, only unlisted. Check
everything before pushing. For any later fix, raise `Version` in the csproj and in the other places that hard-code
0.1.0, which `git grep -nF 0.1.0` lists: the verifier's nupkg path in `.github/workflows/tree-sitter-contract.yml` and
in the "Reproduce verification" block of `docs/tree-sitter-grammars.md`, the fixed-version comment in
`tests/run-all.sh`, the "The package version stays 0.1.0" sentence in `README.md` (packed as the package readme), and
this checklist's file names and version mentions. The code itself hard-codes no version: the csproj's
`GenerateBuildInfo` target writes `Version` into the constant `BuildInfo.Version` (a generated file in `obj/`), which
the Responses `User-Agent` and the MCP `clientInfo` send. Set `NUGET_API_KEY` to the step 3 key (scoped to `codeninja*`,
or set separate keys for the sibling and pointer pushes), then push every sibling RID package before the pointer
package. **Stop immediately and do not publish the pointer package if any sibling push fails** — a published pointer
cannot be deleted and would reference missing sibling packages:

```bash
(
  set -euo pipefail
  for rid in linux-x64 linux-arm64 osx-x64 osx-arm64 win-x64 win-arm64 any; do
    dotnet nuget push "nupkg/codeninja.$rid.0.1.0.nupkg" --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json
  done
  dotnet nuget push nupkg/codeninja.0.1.0.nupkg --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json
)
```

Running inside a subshell with `set -euo pipefail` stops at the first failed sibling push before reaching the pointer
push (without exiting your interactive shell). If using two separate keys (`codeninja.*` and `codeninja`), pass
`"$NUGET_SIBLINGS_API_KEY"` inside the loop and `"$NUGET_POINTER_API_KEY"` on the pointer push. If a sibling push fails
partway through, fix the failure and confirm all seven sibling packages are published before pushing
`codeninja.0.1.0.nupkg`.

nuget.org validates and indexes the package before it can be installed, which can take a few minutes. Then install it
from nuget.org into an empty folder and check its version:

```bash
rm -rf nuget-check
dotnet tool install codeninja --tool-path ./nuget-check --source https://api.nuget.org/v3/index.json --no-http-cache
./nuget-check/codeninja --version
```

Finally, update this file's opening paragraph to say the package is published.
