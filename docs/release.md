# Release checklist

Both workflows are manual; pushes, tags and PRs don't run tests or publish.

## Before publishing

1. Set `Version` in `src/CodeNinja/CodeNinja.csproj`, update the [installation examples](../README.md#installation) (README is packed into the tool), commit and push the release branch. The workflow reads `Version` from MSBuild: `1.0.0` produces tag `v1.0.0` and asset `codeninja.1.0.0.zip`.
2. First public release: set `Authors`, `RepositoryUrl` and `PackageLicenseExpression` (`MIT`, matching the root `LICENSE`) in the project, and check [bundled notices](#bundled-notices).
3. For NuGet.org, do the [one-time setup](#nugetorg-setup) (skip for GitHub-only).
4. Run **Actions → Tree-sitter R5 contract → Run workflow** on the same ref to check Linux and macOS (x64 and Arm64) and Windows (x64). See [tree-sitter grammars](tree-sitter-grammars.md) for coverage.

## Publish

Run **Actions → Publish → Run workflow** ([publish.yml](../.github/workflows/publish.yml)) on the release branch. Leave **Also publish the .NET tool to NuGet.org** unchecked for GitHub only, or check it for both.

The workflow runs `tests/run-all.sh` on Linux and `docs/verify-tree-sitter-package.py --test-missing-grammar` on the packed tool. It creates a GitHub Release at that commit with a ZIP containing one portable package, `codeninja.<version>.nupkg`. To install without NuGet.org, extract the ZIP to `./nupkg` and run `dotnet tool install -g codeninja --source ./nupkg`.

If checked, the NuGet job pushes that same package **after** the GitHub Release. A failed push doesn't affect the GitHub Release. If NuGet.org hasn't accepted the package, fix the publishing issue and re-run the failed job. Accepted versions can't be overwritten or deleted (only unlisted), so content changes need a new `Version` and release.

After NuGet.org validation and indexing, verify in a fresh directory:

```bash
dotnet tool install codeninja --version 1.0.0 --tool-path ./nuget-check --source https://api.nuget.org/v3/index.json --no-http-cache
./nuget-check/codeninja --version
```

## NuGet.org setup

Before the first push, confirm `codeninja` is available (HTTP 404 and zero hits) or owned by your account:

```bash
curl -s -o /dev/null -w '%{http_code}\n' https://api.nuget.org/v3-flatcontainer/codeninja/index.json
curl -fsS 'https://azuresearch-usnc.nuget.org/query?q=packageid:codeninja&prerelease=true' | jq '.totalHits'
```

If another owner holds the ID, stop and pick a different package name. Create a NuGet.org API key for the intended owner with **Push new packages and package versions** scoped to `codeninja` and save it as `NUGET_API_KEY` under **Settings → Secrets and variables → Actions**. GitHub Releases use the built-in `GITHUB_TOKEN`.

## Bundled notices

Keep the query licenses and provenance in `src/CodeNinja/CodeIntel/Queries/` and the 18 notices for `TreeSitter.Managed`, its Unicode/ICU decoding code, the tree-sitter core and the 15 grammar repositories in `src/CodeNinja/CodeIntel/GrammarLicenses/`. The package also includes the root `LICENSE` as `CodeIntel/Queries/LICENSE` for CodeNinja-authored queries and supplements. See [tree-sitter grammars](tree-sitter-grammars.md).

The tool also bundles NuGet dependency DLLs without their license files:

- MIT: `Microsoft.Extensions.AI`, `Microsoft.Extensions.AI.Abstractions`, `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.Logging`, `System.CommandLine`, `System.Numerics.Tensors`, `YamlDotNet`, `Humanizer`
- Apache-2.0: `ModelContextProtocol`
- Open Source Maintenance Fee EULA (`OSMFEULA.txt`): `JsonSchema.Net` 9.7.0, `JsonPointer.Net` 7.1.0, `Json.More.Net` 3.1.0 (MIT source; binaries require a fee for revenue-generating users with US$10,000+ annual gross revenue)

Check your license and distribution against these terms and ship any required notices.
