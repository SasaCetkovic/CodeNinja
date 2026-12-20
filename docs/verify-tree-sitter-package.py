"""Verify R5 distribution and execution in an isolated extraction of the packed RID-specific tool packages."""
import hashlib
import json
import pathlib
import platform
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import xml.sax.saxutils
import zipfile

root = pathlib.Path(__file__).resolve().parents[1]
fallback = "R5: build natives from the binding repository at 8cae484bc033dac6e492ed15166877f3d784850f or fork it"
verified_probe_rids = ("linux-x64", "linux-arm64", "osx-x64", "osx-arm64")
platform_rids = ("linux-x64", "linux-arm64", "osx-x64", "osx-arm64", "win-x64", "win-arm64")
all_tool_rids = (*platform_rids, "any")
grammars = ("tree-sitter", "tree-sitter-c-sharp", "tree-sitter-go", "tree-sitter-python", "tree-sitter-rust", "tree-sitter-typescript", "tree-sitter-tsx", "tree-sitter-javascript")
families = ("c-sharp", "go", "python", "rust", "typescript", "javascript")

probe_source = r'''
using System.Text.Json;
using CodeNinja.CodeIntel;

var expectedQueries = new Dictionary<string, string>(StringComparer.Ordinal);
using (var doc = JsonDocument.Parse(File.ReadAllText(args[0])))
{
    foreach (var prop in doc.RootElement.EnumerateObject())
    {
        expectedQueries[prop.Name] = prop.Value.GetString()!;
    }
}
var assembly = typeof(CodeParser).Assembly;
var resourceNames = assembly.GetManifestResourceNames();
foreach (var (resourceName, expectedText) in expectedQueries)
{
    Require(resourceNames.Contains(resourceName), $"Missing resource {resourceName}");
}
foreach (var language in LanguageRegistry.Default.Definitions)
{
    var family = language.GrammarName == "tsx" ? "typescript" : language.GrammarName;
    var resourceName = $"CodeNinja.CodeIntel.Queries.{family}.tags.scm";
    Require(expectedQueries.TryGetValue(resourceName, out var expectedText), $"Unexpected query family {resourceName}");
    Require(language.LoadTagsQuery() == expectedText, $"Changed query {resourceName}");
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
    var language = LanguageRegistry.Default.FindByPath("sample" + sample.Extension)!;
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


def host_rid():
    system = platform.system().lower()
    machine = platform.machine().lower()
    os_part = {"linux": "linux", "darwin": "osx", "windows": "win"}.get(system)
    arch_part = {"x86_64": "x64", "amd64": "x64", "aarch64": "arm64", "arm64": "arm64"}.get(machine)
    return f"{os_part}-{arch_part}" if os_part and arch_part else None


def check_notice(package, prefix, relative):
    source = root / "src/CodeNinja" / relative
    require(source.is_file(), f"Missing source notice {relative}")
    require(prefix + relative in package.namelist(), f"Missing packaged notice {prefix}{relative}")
    require(package.read(prefix + relative) == source.read_bytes(), f"Changed packaged notice {prefix}{relative}")


def check_notices_and_queries(package, prefix):
    expected_queries = {}
    for family in families:
        directory = root / "src/CodeNinja/CodeIntel/Queries" / family
        require((directory / "tags.scm").is_file(), f"Missing source query family {family}")
        for filename in ("LICENSE", "provenance.json"):
            check_notice(package, prefix, f"CodeIntel/Queries/{family}/{filename}")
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
    check_notice(package, prefix, ledger)
    notices = json.loads((root / "src/CodeNinja" / ledger).read_bytes())
    require(bool(notices), "Empty pinned native notice ledger")
    for notice in notices:
        check_notice(package, prefix, "CodeIntel/NativeLicenses/" + notice["licenseFile"])
    return expected_queries


def localname(tag):
    return tag.rsplit("}", 1)[-1]


def read_nuspec_metadata(package, label):
    nuspecs = [n for n in package.namelist() if "/" not in n and n.endswith(".nuspec")]
    require(len(nuspecs) == 1, f"Expected one root .nuspec in {label}, found {nuspecs}")
    tree = ET.fromstring(package.read(nuspecs[0]))
    metadata = next((child for child in tree if localname(child.tag) == "metadata"), None)
    require(metadata is not None, f"Missing <metadata> in {label}/{nuspecs[0]}")
    pkg_id = next((child.text.strip() for child in metadata if localname(child.tag) == "id" and child.text and child.text.strip()), None)
    version = next((child.text.strip() for child in metadata if localname(child.tag) == "version" and child.text and child.text.strip()), None)
    require(bool(pkg_id) and bool(version), f"Missing <id> or <version> in {label}/{nuspecs[0]}")
    return pkg_id, version


def native_library_name(rid, grammar):
    if rid.startswith("linux-"):
        return f"lib{grammar}.so"
    if rid.startswith("osx-"):
        return f"lib{grammar}.dylib"
    if rid.startswith("win-"):
        return f"{grammar}.dll"
    require(False, f"Unsupported RID native library naming for {rid}")


def inspect_pointer(package_path):
    with zipfile.ZipFile(package_path) as package:
        pointer_id, version = read_nuspec_metadata(package, package_path.name)
        settings_path = "tools/any/any/DotnetToolSettings.xml"
        require(settings_path in package.namelist(), f"Missing pointer settings {settings_path}")
        tree = ET.fromstring(package.read(settings_path))
        listed = {}
        for node in tree.findall(".//RuntimeIdentifierPackage"):
            rid = node.attrib.get("RuntimeIdentifier")
            sibling_id = node.attrib.get("Id")
            require(bool(rid) and bool(sibling_id), f"Malformed RuntimeIdentifierPackage entry in {settings_path}")
            require(rid not in listed, f"Duplicate RuntimeIdentifierPackage entry for {rid}")
            listed[rid] = sibling_id
        for rid in all_tool_rids:
            expected_id = f"{pointer_id}.{rid}"
            require(listed.get(rid) == expected_id, f"Pointer package missing or mismatched RID entry for {rid}: expected {expected_id}, got {listed}")
        for rid, sibling_id in listed.items():
            expected_id = f"{pointer_id}.{rid}"
            require(sibling_id == expected_id, f"Unexpected sibling id for advertised RID {rid}: expected {expected_id}, got {sibling_id}")
        return pointer_id, version, listed


def verify_sibling_metadata(package, package_path, expected_id, expected_version):
    actual_id, actual_version = read_nuspec_metadata(package, package_path.name)
    require(actual_id.lower() == expected_id.lower(),
            f"Sibling package id mismatch in {package_path.name}: expected {expected_id}, found {actual_id}")
    require(actual_version == expected_version,
            f"Sibling package version mismatch in {package_path.name}: expected {expected_version}, found {actual_version}")


def inspect_rid_package(package, rid, advertised_platform_rids):
    prefix = f"tools/net11.0/{rid}/"
    names = set(package.namelist())
    for filename in ("TreeSitter.dll", "CodeNinja.dll", "CodeNinja.deps.json", "CodeNinja.runtimeconfig.json"):
        require(prefix + filename in names, f"Missing packaged {prefix}{filename}")
    deps = json.loads(package.read(prefix + "CodeNinja.deps.json"))
    target = deps["targets"][deps["runtimeTarget"]["name"]]
    native_entries = target.get("TreeSitter.DotNet/1.3.0", {}).get("native", {})
    for grammar in grammars:
        flat = native_library_name(rid, grammar)
        require(prefix + flat in names and package.getinfo(prefix + flat).file_size > 0, f"Missing native asset {rid}/{flat}")
        dep_key = f"runtimes/{rid}/native/{flat}"
        require(dep_key in native_entries, f"Missing native deps metadata {rid}/{grammar}")
    # A RID package must not carry other RIDs' native binaries.
    for other_rid in advertised_platform_rids:
        if other_rid != rid:
            require(not any(f"runtimes/{other_rid}/" in name for name in names), f"Unexpected {other_rid} asset inside {rid} package")
    foreign_suffixes = {
        "linux": (".dylib", ".dll"),
        "osx": (".so", ".dll"),
        "win": (".so", ".dylib"),
    }.get(rid.split("-", 1)[0], ())
    for name in names:
        if name.startswith(prefix) and "/" not in name[len(prefix):]:
            leaf = name[len(prefix):]
            if leaf.startswith(("tree-sitter", "libtree-sitter")) and leaf.endswith(foreign_suffixes):
                require(False, f"Unexpected foreign native asset {leaf} inside {rid} package")
    return check_notices_and_queries(package, prefix)


def inspect_any_package(package, advertised_platform_rids=platform_rids):
    prefix = "tools/net11.0/any/"
    names = set(package.namelist())
    for filename in ("TreeSitter.dll", "CodeNinja.dll", "CodeNinja.deps.json", "CodeNinja.runtimeconfig.json"):
        require(prefix + filename in names, f"Missing packaged {prefix}{filename}")
    deps = json.loads(package.read(prefix + "CodeNinja.deps.json"))
    target = deps["targets"][deps["runtimeTarget"]["name"]]
    runtime_targets = target.get("TreeSitter.DotNet/1.3.0", {}).get("runtimeTargets", {})
    for rid in advertised_platform_rids:
        for grammar in grammars:
            relative = f"runtimes/{rid}/native/{native_library_name(rid, grammar)}"
            require(prefix + relative in names and package.getinfo(prefix + relative).file_size > 0, f"Missing native asset {rid}/{grammar}")
            metadata = runtime_targets.get(relative, {})
            require(metadata.get("rid") == rid and metadata.get("assetType") == "native", f"Missing native runtimeTargets metadata {rid}/{grammar}")
    return check_notices_and_queries(package, prefix)


def run_probe(package, prefix, expected_queries):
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
<PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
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


def reject_missing_runtime_targets(any_package_path, advertised_platform_rids=platform_rids):
    prefix = "tools/net11.0/any/"
    with tempfile.TemporaryDirectory(prefix="codeninja-r5-negative-") as scratch:
        broken = pathlib.Path(scratch) / "missing-runtime-targets.nupkg"
        with zipfile.ZipFile(any_package_path) as original, zipfile.ZipFile(broken, "w", compression=zipfile.ZIP_DEFLATED) as changed:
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
                inspect_any_package(changed, advertised_platform_rids)
            except RuntimeError as error:
                require("Missing native runtimeTargets metadata" in str(error), f"Unexpected negative probe failure: {error}")
            else:
                require(False, "Probe accepted removed native runtimeTargets while native files remained intact")
        print("Negative R5 package probe passed: removed native runtimeTargets rejected with native files intact.")


def sibling_package(pointer_path, sibling_id, version):
    expected = f"{sibling_id}.{version}.nupkg"
    candidate = pointer_path.with_name(expected)
    if not candidate.is_file():
        lower = expected.lower()
        matches = [p for p in pointer_path.parent.iterdir() if p.is_file() and p.name.lower() == lower]
        if len(matches) == 1:
            candidate = matches[0]
    require(candidate.is_file(), f"Missing sibling RID package {expected} next to {pointer_path.name}")
    return candidate


def verify_packages(pointer_path, test_missing_runtime_targets=False, run_probes=True):
    pointer_path = pathlib.Path(pointer_path)
    pointer_id, version, listed = inspect_pointer(pointer_path)
    advertised_platform_rids = tuple(rid for rid in listed if rid != "any")
    expected_queries = None
    for rid in advertised_platform_rids:
        rid_path = sibling_package(pointer_path, listed[rid], version)
        with zipfile.ZipFile(rid_path) as rid_pkg:
            verify_sibling_metadata(rid_pkg, rid_path, listed[rid], version)
            expected_queries = inspect_rid_package(rid_pkg, rid, advertised_platform_rids)
    any_path = sibling_package(pointer_path, listed["any"], version)
    with zipfile.ZipFile(any_path) as any_pkg:
        verify_sibling_metadata(any_pkg, any_path, listed["any"], version)
        expected_queries = inspect_any_package(any_pkg, advertised_platform_rids)

    if run_probes:
        current_rid = host_rid()
        if current_rid in verified_probe_rids and current_rid in listed:
            host_path = sibling_package(pointer_path, listed[current_rid], version)
            with zipfile.ZipFile(host_path) as host_pkg:
                run_probe(host_pkg, f"tools/net11.0/{current_rid}/", expected_queries)
        with zipfile.ZipFile(any_path) as any_pkg:
            run_probe(any_pkg, "tools/net11.0/any/", expected_queries)

    if test_missing_runtime_targets:
        reject_missing_runtime_targets(any_path, advertised_platform_rids)
    probe_note = " and packaged execution" if run_probes else ""
    print(f"R5 packages verified ({pointer_id} {version}): pointer + {len(advertised_platform_rids)} RID packages "
          f"({', '.join(advertised_platform_rids)}) + any fallback, eight native libraries each, exact embedded queries, "
          f"pinned license notices{probe_note}.")


if __name__ == "__main__":
    verify_packages(sys.argv[1], test_missing_runtime_targets="--test-missing-runtime-targets" in sys.argv[2:])
