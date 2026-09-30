"""Verify R5 distribution and execution in an isolated extraction of the packed tool."""
import hashlib
import json
import pathlib
import shutil
import subprocess
import sys
import tempfile
import xml.sax.saxutils
import zipfile

root = pathlib.Path(__file__).resolve().parents[1]
fallback = "R5: build natives from the binding repository at 8cae484bc033dac6e492ed15166877f3d784850f or fork it"
rids = ("linux-x64", "linux-arm64", "osx-x64", "osx-arm64")
grammars = ("tree-sitter", "tree-sitter-c-sharp", "tree-sitter-go", "tree-sitter-python", "tree-sitter-rust", "tree-sitter-typescript", "tree-sitter-tsx", "tree-sitter-javascript")
families = ("c-sharp", "go", "python", "rust", "typescript", "javascript")
prefix = "tools/net10.0/any/"

probe_source = r'''
using System.Text.Json;
using CodeNinja.CodeIntel;

var expectedQueries = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(args[0]))!;
var assembly = typeof(CodeParser).Assembly;
var resourceNames = assembly.GetManifestResourceNames();
foreach (var language in LanguageRegistry.Default.Definitions)
{
    Require(resourceNames.Contains(language.QueryResourceName), $"Missing resource {language.QueryResourceName}");
    Require(language.LoadTagsQuery() == expectedQueries[language.QueryResourceName], $"Changed query {language.QueryResourceName}");
}
var samples = new (string Extension, string Source, string DefinitionKind, string DefinitionName, string ReferenceKind, string ReferenceName)[]
{
    (".cs", "class Widget { void Run() { this.Run(); } }", "definition.class", "Widget", "reference.send", "Run"),
    (".go", "package main\nfunc helper() {}\nfunc main() { helper() }", "definition.function", "helper", "reference.call", "helper"),
    (".py", "def helper():\n    pass\nhelper()\n", "definition.function", "helper", "reference.call", "helper"),
    (".rs", "fn helper() {} fn main() { helper(); }", "definition.function", "helper", "reference.call", "helper"),
    (".ts", "interface Widget { run(): void; } function helper() {} helper();", "definition.interface", "Widget", "reference.call", "helper"),
    (".tsx", "interface Widget { run(): void; } function helper() { return <div/>; } helper();", "definition.interface", "Widget", "reference.call", "helper"),
    (".js", "function helper() {} helper();", "definition.function", "helper", "reference.call", "helper"),
    (".jsx", "function helper() { return <div/>; } helper();", "definition.function", "helper", "reference.call", "helper")
};
foreach (var sample in samples)
{
    var language = LanguageRegistry.Default.FindByExtension(sample.Extension)!;
    var result = new CodeParser().Parse(language, sample.Source);
    Require(!result.HasSyntaxErrors, $"Syntax errors for {language.Name}");
    Require(result.Captures.Any(c => c.Name == sample.DefinitionName && c.CaptureName == sample.DefinitionKind), $"Missing definition for {language.Name}");
    Require(result.Captures.Any(c => c.Name == sample.ReferenceName && c.CaptureName == sample.ReferenceKind), $"Missing reference for {language.Name}");
}
Console.WriteLine("Isolated packaged R5 probe passed: exact query resources and all supported grammars.");
static void Require(bool condition, string detail)
{
    if (!condition) throw new InvalidOperationException($"R5: {detail}. Fallback: build natives from the binding repository or fork it.");
}
'''


def require(condition, detail):
    if not condition:
        raise RuntimeError(f"{detail}. {fallback}")


def check_notice(package, relative):
    source = root / "src/CodeNinja" / relative
    require(source.is_file(), f"Missing source notice {relative}")
    require(prefix + relative in package.namelist(), f"Missing packaged notice {relative}")
    require(package.read(prefix + relative) == source.read_bytes(), f"Changed packaged notice {relative}")


def inspect(package):
    names = set(package.namelist())
    for filename in ("TreeSitter.dll", "CodeNinja.dll", "CodeNinja.deps.json", "CodeNinja.runtimeconfig.json"):
        require(prefix + filename in names, f"Missing packaged {filename}")
    deps = json.loads(package.read(prefix + "CodeNinja.deps.json"))
    target = deps["targets"][deps["runtimeTarget"]["name"]]
    runtime_targets = target.get("TreeSitter.DotNet/1.3.0", {}).get("runtimeTargets", {})
    for rid in rids:
        suffix = ".so" if rid.startswith("linux-") else ".dylib"
        for grammar in grammars:
            relative = f"runtimes/{rid}/native/lib{grammar}{suffix}"
            require(prefix + relative in names and package.getinfo(prefix + relative).file_size > 0, f"Missing native asset {rid}/{grammar}")
            metadata = runtime_targets.get(relative, {})
            require(metadata.get("rid") == rid and metadata.get("assetType") == "native", f"Missing native runtimeTargets metadata {rid}/{grammar}")
    expected_queries = {}
    for family in families:
        directory = root / "src/CodeNinja/CodeIntel/Queries" / family
        require((directory / "tags.scm").is_file(), f"Missing source query family {family}")
        for filename in ("LICENSE", "provenance.json"):
            check_notice(package, f"CodeIntel/Queries/{family}/{filename}")
        query = (directory / "tags.scm").read_bytes()
        sources = json.loads((directory / "provenance.json").read_bytes())["sources"]
        require(len(sources) == (2 if family == "typescript" else 1), f"Wrong query component count {family}")
        offset = 0
        for index, source in enumerate(sources):
            length = source["byteLength"]
            component = query[offset:offset + length]
            require(len(component) == length and hashlib.sha256(component).hexdigest() == source["sha256"], f"Changed pinned query component {family}/{index}")
            offset += length
            if index < len(sources) - 1:
                require(query[offset:offset + 1] == b"\n", f"Missing query composition separator {family}")
                offset += 1
        require(offset == len(query), f"Extra bytes in pinned query {family}")
        expected_queries[f"CodeNinja.CodeIntel.Queries.{family}.tags.scm"] = query.decode("utf-8")
    ledger = "CodeIntel/NativeLicenses/provenance.json"
    check_notice(package, ledger)
    notices = json.loads((root / "src/CodeNinja" / ledger).read_bytes())
    require(bool(notices), "Empty pinned native notice ledger")
    for notice in notices:
        check_notice(package, "CodeIntel/NativeLicenses/" + notice["licenseFile"])
    return expected_queries


def run_probe(package, expected_queries):
    with tempfile.TemporaryDirectory(prefix="codeninja-r5-probe-") as scratch:
        scratch = pathlib.Path(scratch)
        product = scratch / "product"
        product.mkdir()
        for name in package.namelist():
            if name.startswith(prefix) and not name.endswith("/"):
                path = product / name.removeprefix(prefix)
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(package.read(name))
        project = scratch / "probe"
        project.mkdir()
        hint = xml.sax.saxutils.escape(str(product / "CodeNinja.dll"))
        (project / "Probe.csproj").write_text(f'''<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
<ItemGroup><Reference Include="CodeNinja"><HintPath>{hint}</HintPath><Private>false</Private></Reference></ItemGroup>
</Project>''')
        (project / "Program.cs").write_text(probe_source)
        build = subprocess.run(["dotnet", "build", str(project / "Probe.csproj"), "-o", str(scratch / "build"),
                                f"-p:BaseIntermediateOutputPath={scratch / 'obj'}/", "--nologo", "--verbosity", "quiet"],
                               cwd=scratch, capture_output=True, text=True)
        require(build.returncode == 0, "Isolated probe compilation failed: " + build.stdout + build.stderr)
        shutil.copyfile(scratch / "build/Probe.dll", product / "Probe.dll")
        queries = scratch / "expected-queries.json"
        queries.write_text(json.dumps(expected_queries))
        probe = subprocess.run(["dotnet", "exec", "--depsfile", str(product / "CodeNinja.deps.json"),
                                "--runtimeconfig", str(product / "CodeNinja.runtimeconfig.json"),
                                str(product / "Probe.dll"), str(queries)], cwd=product, capture_output=True, text=True)
        require(probe.returncode == 0, "Isolated packaged grammar/resource probe failed: " + probe.stdout + probe.stderr)
        print(probe.stdout.strip())


def reject_missing_runtime_targets(package_path):
    with tempfile.TemporaryDirectory(prefix="codeninja-r5-negative-") as scratch:
        broken = pathlib.Path(scratch) / "missing-runtime-targets.nupkg"
        with zipfile.ZipFile(package_path) as original, zipfile.ZipFile(broken, "w", compression=zipfile.ZIP_DEFLATED) as changed:
            for item in original.infolist():
                data = original.read(item.filename)
                if item.filename == prefix + "CodeNinja.deps.json":
                    deps = json.loads(data)
                    for target in deps["targets"].values():
                        for library in target.values():
                            library.pop("runtimeTargets", None)
                    data = json.dumps(deps).encode()
                changed.writestr(item, data)
        with zipfile.ZipFile(broken) as changed:
            try:
                inspect(changed)
            except RuntimeError as error:
                require("Missing native runtimeTargets metadata" in str(error), f"Unexpected negative probe failure: {error}")
            else:
                require(False, "Probe accepted removed native runtimeTargets while native files remained intact")
        print("Negative R5 package probe passed: removed native runtimeTargets rejected with native files intact.")


if __name__ == "__main__":
    with zipfile.ZipFile(sys.argv[1]) as package:
        run_probe(package, inspect(package))
    if "--test-missing-runtime-targets" in sys.argv[2:]:
        reject_missing_runtime_targets(sys.argv[1])
    print("R5 package verified: four RIDs, eight native libraries each, exact embedded queries, pinned license notices and packaged execution.")
