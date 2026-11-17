# Release checklist

The `codeninja` package is not published on nuget.org. The NuGet publish was descoped from Epic 8 on 2026-10-03 and
moved to this separate release step. The steps are manual and owned by the release maintainer; there is no publish
workflow. Until the package is published, the [README](../README.md#installation) installs the tool from a local pack.

## 1. Choose a license and add `LICENSE`

Choose the project license, one with an SPDX identifier (step 2's `PackageLicenseExpression` accepts only an SPDX
expression), and add its text as `LICENSE` at the repository root (`.gitignore` already un-ignores it).

The package also redistributes third-party notices that must remain inside it: the upstream license and `provenance.json`
of each tags query in `src/CodeNinja/CodeIntel/Queries/`, and the tree-sitter binding, core and grammar notices in
`src/CodeNinja/CodeIntel/NativeLicenses/` (see [tree-sitter-grammars.md](tree-sitter-grammars.md)). They are packed
under `tools/net11.0/any/CodeIntel/`.

It also bundles its NuGet dependencies' assemblies in `tools/net11.0/any/`, with none of their license files:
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

## 3. Claim the `codeninja` ID

- Check that the ID is still free: `https://api.nuget.org/v3-flatcontainer/codeninja/index.json` returns 404 and
  `https://azuresearch-usnc.nuget.org/query?q=packageid:codeninja&prerelease=true` returns `"totalHits":0` (both last
  checked 2026-10-03). If it is taken, choose another `PackageId` first and use it for every package name in this
  checklist and in the README install commands.
- Choose the nuget.org account (personal or organization) that will own the package.
- On that account, create an API key with the push scope for new packages and package versions, limited to the glob
  pattern `codeninja`.
- There is no separate registration: the first push in step 5 registers the ID to the owning account.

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

The file name carries `Version` from the csproj (0.1.0 today). The package check unpacks the ~620 MB tools payload under
`TMPDIR`, so the block points it at the gitignored `e2e-out/r5-tmp` instead of `/tmp`, which can be a small tmpfs; that
folder needs about 700 MB free. `TMPDIR` must name a folder that already exists, because Python's `tempfile` silently
falls back to `/tmp` when it does not. The nuspec must show `<authors>` with the chosen value,
`<license type="expression">` with the chosen license, a `url` on `<repository>`, and `<readme>README.md</readme>`.

nuget.org never accepts the same ID and version twice, and a pushed version cannot be deleted, only unlisted. Check
everything before pushing. For any later fix, raise `Version` in the csproj and in the other places that hard-code
0.1.0, which `git grep -nF 0.1.0` lists: the verifier's nupkg path in `.github/workflows/tree-sitter-contract.yml` and
in the "Reproduce verification" block of `docs/tree-sitter-grammars.md`, the fixed-version comment in
`tests/run-all.sh`, the "The package version stays 0.1.0" sentence in `README.md` (packed as the package readme), and
this checklist's file names and version mentions. The code itself hard-codes no version: the csproj's
`GenerateBuildInfo` target writes `Version` into the constant `BuildInfo.Version` (a generated file in `obj/`), which
the Responses `User-Agent` and the MCP `clientInfo` send. Set
`NUGET_API_KEY` to the step 3 key, then push:

```bash
dotnet nuget push nupkg/codeninja.0.1.0.nupkg --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json
```

nuget.org validates and indexes the package before it can be installed, which can take a few minutes. Then install it
from nuget.org into an empty folder and check its version:

```bash
rm -rf nuget-check
dotnet tool install codeninja --tool-path ./nuget-check --source https://api.nuget.org/v3/index.json --no-http-cache
./nuget-check/codeninja --version
```

Finally, update this file's opening paragraph to say the package is published.
