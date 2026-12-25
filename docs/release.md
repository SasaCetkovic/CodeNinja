# Release checklist

Both workflows are manual. Pushes, tags and pull requests don't run tests or publish anything.

## Before publishing

1. Set `Version` in `src/CodeNinja/CodeNinja.csproj` and update the [installation examples](../README.md#installation). The README is packed into the tool. Commit the changes and push the branch you intend to release. The workflow reads the package version from MSBuild; `1.0.0` produces tag `v1.0.0` and asset `codeninja.1.0.0.zip`.
2. Before the first public release, choose a license with an SPDX identifier, add `LICENSE` at the repo root, and set `Authors`, `RepositoryUrl` and `PackageLicenseExpression` in the project. Check the [bundled notices](#bundled-notices) below.
3. For NuGet.org, complete the [one-time setup](#nugetorg-setup) below. Skip it for GitHub-only releases.
4. For cross-platform verification, run **Actions → Tree-sitter R5 contract → Run workflow** on the same ref. See [tree-sitter grammars](tree-sitter-grammars.md) for coverage.

## Publish

Open **Actions → Publish → Run workflow**, select the release branch and leave **Also publish the .NET tool to NuGet.org** unchecked for GitHub only. Check it to publish to both destinations.

[Publish](../.github/workflows/publish.yml) runs `tests/run-all.sh` on Linux, verifies the packed tool with `docs/verify-tree-sitter-package.py`, then creates a GitHub Release at the selected commit. The ZIP contains all eight `.nupkg` files. Extract it into `./nupkg` and run `dotnet tool install -g codeninja --source ./nupkg` to install without NuGet.org.

If selected, the NuGet job runs **after** the GitHub Release and uses the same packages. It pushes the seven runtime packages first and the `codeninja` pointer last. A failed push stops the job. The GitHub Release remains available.

NuGet.org versions cannot be overwritten or deleted, only unlisted. If no package was accepted, fix the problem and re-run the failed job. For a partial push, check which IDs and versions you own on NuGet.org and use `dotnet nuget push` on only the missing packages from the release ZIP. **Never push the pointer until all seven runtime packages have succeeded.** For changes to package contents, bump `Version` and create a new release.

After NuGet.org validation and indexing, check the published version in a fresh directory:

```bash
dotnet tool install codeninja --version 1.0.0 --tool-path ./nuget-check --source https://api.nuget.org/v3/index.json --no-http-cache
./nuget-check/codeninja --version
```

## NuGet.org setup

Before the first push, confirm that all eight IDs are available (`flat=404` and `hits=0`) or already owned by your account:

```bash
for id in codeninja codeninja.linux-x64 codeninja.linux-arm64 codeninja.osx-x64 codeninja.osx-arm64 codeninja.win-x64 codeninja.win-arm64 codeninja.any; do
  flat="$(curl -s -o /dev/null -w '%{http_code}' "https://api.nuget.org/v3-flatcontainer/$id/index.json")"
  hits="$(curl -s "https://azuresearch-usnc.nuget.org/query?q=packageid:$id&prerelease=true" | jq -r '.totalHits')"
  printf '%-24s flat=%s hits=%s\n' "$id" "$flat" "$hits"
done
```

If another owner has any ID, stop and choose a different package family. Create a NuGet.org API key for the intended owner with **Push new packages and package versions** scoped to `codeninja*`. A key scoped only to `codeninja` cannot push the runtime packages. Save it as `NUGET_API_KEY` under **Settings → Secrets and variables → Actions**. GitHub Releases use the built-in `GITHUB_TOKEN`.

## Bundled notices

Keep the bundled tree-sitter notices in `src/CodeNinja/CodeIntel/Queries/` and `src/CodeNinja/CodeIntel/NativeLicenses/` (see [tree-sitter-grammars.md](tree-sitter-grammars.md)).

The tool packages also bundle NuGet dependency DLLs without their license files:

- MIT: `Microsoft.Extensions.AI`, `Microsoft.Extensions.AI.Abstractions`, `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Logging`, `System.CommandLine`, `System.Numerics.Tensors`, `TreeSitter.DotNet`, `YamlDotNet`, `Humanizer`
- Apache-2.0: `ModelContextProtocol`
- Open Source Maintenance Fee EULA (`OSMFEULA.txt`): `JsonSchema.Net` 9.7.0, `JsonPointer.Net` 7.1.0, `Json.More.Net` 3.1.0 (MIT source, but binaries require a fee for revenue-generating users with US$10,000+ annual gross revenue)

Check your chosen license and distribution against these terms and ship any notices they require.
