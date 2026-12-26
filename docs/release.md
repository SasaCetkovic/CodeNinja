# Release checklist

Both workflows are manual; pushes, tags and PRs don't run tests or publish.

## Before publishing

1. Set `Version` in `src/CodeNinja/CodeNinja.csproj`, update the [installation examples](../README.md#installation) (README is packed into the tool), commit and push the release branch. The workflow reads `Version` from MSBuild: `1.0.0` produces tag `v1.0.0` and asset `codeninja.1.0.0.zip`.
2. First public release: pick an SPDX license, add `LICENSE` at the repo root, set `Authors`, `RepositoryUrl` and `PackageLicenseExpression` in the project, and check [bundled notices](#bundled-notices).
3. For NuGet.org, do the [one-time setup](#nugetorg-setup) (skip for GitHub-only).
4. For cross-platform checks, run **Actions → Tree-sitter R5 contract → Run workflow** on the same ref (coverage in [tree-sitter grammars](tree-sitter-grammars.md)).

## Publish

Run **Actions → Publish → Run workflow** ([publish.yml](../.github/workflows/publish.yml)) on the release branch. Leave **Also publish the .NET tool to NuGet.org** unchecked for GitHub only, or check it for both.

The workflow runs `tests/run-all.sh` on Linux, verifies the packed tool with `docs/verify-tree-sitter-package.py` and creates a GitHub Release at that commit with a ZIP of all eight `.nupkg` files. To install without NuGet.org, extract the ZIP to `./nupkg` and run `dotnet tool install -g codeninja --source ./nupkg`.

If checked, the NuGet job runs **after** the GitHub Release using the same packages, pushing the seven runtime packages before the `codeninja` pointer. A failed push stops the job without affecting the GitHub Release.

NuGet.org versions can't be overwritten or deleted (only unlisted), so content changes need a new `Version` and release. If no package was accepted, fix it and re-run the failed job. For a partial push, check which IDs and versions you own on NuGet.org and `dotnet nuget push` only the missing packages from the release ZIP. **Never push the `codeninja` pointer until all seven runtime packages succeed.**

After NuGet.org validation and indexing, verify in a fresh directory:

```bash
dotnet tool install codeninja --version 1.0.0 --tool-path ./nuget-check --source https://api.nuget.org/v3/index.json --no-http-cache
./nuget-check/codeninja --version
```

## NuGet.org setup

Before the first push, confirm all eight IDs are free (`flat=404`, `hits=0`) or owned by your account:

```bash
for id in codeninja codeninja.linux-x64 codeninja.linux-arm64 codeninja.osx-x64 codeninja.osx-arm64 codeninja.win-x64 codeninja.win-arm64 codeninja.any; do
  flat="$(curl -s -o /dev/null -w '%{http_code}' "https://api.nuget.org/v3-flatcontainer/$id/index.json")"
  hits="$(curl -s "https://azuresearch-usnc.nuget.org/query?q=packageid:$id&prerelease=true" | jq -r '.totalHits')"
  printf '%-24s flat=%s hits=%s\n' "$id" "$flat" "$hits"
done
```

If another owner holds any ID, stop and pick a different package family. Create a NuGet.org API key for the intended owner with **Push new packages and package versions** scoped to `codeninja*` (`codeninja` alone can't push the runtime packages) and save it as `NUGET_API_KEY` under **Settings → Secrets and variables → Actions**. GitHub Releases use the built-in `GITHUB_TOKEN`.

## Bundled notices

Keep the tree-sitter notices in `src/CodeNinja/CodeIntel/Queries/` and `src/CodeNinja/CodeIntel/NativeLicenses/` (see [tree-sitter-grammars.md](tree-sitter-grammars.md)).

The tool packages also bundle NuGet dependency DLLs without their license files:

- MIT: `Microsoft.Extensions.AI`, `Microsoft.Extensions.AI.Abstractions`, `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Logging`, `System.CommandLine`, `System.Numerics.Tensors`, `TreeSitter.DotNet`, `YamlDotNet`, `Humanizer`
- Apache-2.0: `ModelContextProtocol`
- Open Source Maintenance Fee EULA (`OSMFEULA.txt`): `JsonSchema.Net` 9.7.0, `JsonPointer.Net` 7.1.0, `Json.More.Net` 3.1.0 (MIT source; binaries require a fee for revenue-generating users with US$10,000+ annual gross revenue)

Check your license and distribution against these terms and ship any required notices.
