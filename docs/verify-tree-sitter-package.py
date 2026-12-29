"""Verify the portable .NET tool and probe its managed grammars in an isolated extraction."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile

root = Path(__file__).resolve().parents[1]
prefix = "tools/net11.0/any/"
binding_version = "1.0.0"
grammar_packages = ("Bash", "C", "CSharp", "Cpp", "Css", "Go", "Html", "JavaScript", "Json", "Python", "Rust", "Toml", "Tsx", "TypeScript")
managed_packages = ("TreeSitter.Managed", *(f"TreeSitter.Managed.Grammars.{name}" for name in grammar_packages))
assembly_versions = {name: binding_version for name in managed_packages}
assembly_versions["CodeNinja.Grammars"] = "1.0.0"  # Project containing Razor and Swift.
upstream_families = ("c-sharp", "go", "python", "rust", "typescript", "javascript", "c", "cpp")
local_families = ("bash", "css", "html", "json", "razor", "swift", "toml")
families = (*upstream_families, *local_families)
supplement_families = ("c-sharp", "typescript", "c", "cpp")

probe_source = r'''
using System.Text;
using System.Text.Json;
using CodeNinja.CodeIntel;
using CodeNinja.Exceptions;

Require(!JsonSerializer.IsReflectionEnabledByDefault, "Reflection-based JSON must be disabled in the packaged tool");
using var doc = JsonDocument.Parse(File.ReadAllBytes(args[0]));
var expected = doc.RootElement;
var assembly = typeof(CodeParser).Assembly;
var resources = expected.GetProperty("resources");
foreach (var resource in resources.EnumerateObject())
{
    using var stream = assembly.GetManifestResourceStream(resource.Name);
    Require(stream != null, $"Missing embedded resource {resource.Name}");
    using var bytes = new MemoryStream();
    stream!.CopyTo(bytes);
    Require(bytes.ToArray().SequenceEqual(Encoding.UTF8.GetBytes(resource.Value.GetString()!)), $"Changed embedded resource {resource.Name}");
}
var queries = expected.GetProperty("composed");
var definitions = LanguageRegistry.Default.Definitions;
var expectedGrammars = queries.EnumerateObject().Select(p => p.Name).Append("tsx");
Require(definitions.Select(d => d.GrammarName).Order().SequenceEqual(expectedGrammars.Order()), "Unexpected grammar registrations");
foreach (var language in definitions)
{
    var family = language.GrammarName == "tsx" ? "typescript" : language.GrammarName;
    Require(language.LoadTagsQuery() == queries.GetProperty(family).GetString(), $"Changed composed query for {language.GrammarName}");
}
var samples = new (string Extension, string Source, string DefinitionKind, string DefinitionName, string SecondKind, string SecondName)[]
{
    (".cs", "class Widget { void Run() { this.Run(); } }", "definition.class", "Widget", "reference.send", "Run"),
    (".go", "package main\nfunc helper() {}\nfunc main() { helper() }", "definition.function", "helper", "reference.call", "helper"),
    (".py", "def helper():\n    pass\nhelper()\n", "definition.function", "helper", "reference.call", "helper"),
    (".rs", "fn helper() {} fn main() { helper(); }", "definition.function", "helper", "reference.call", "helper"),
    (".ts", "interface Widget { run(): void; } function helper() {} helper();", "definition.interface", "Widget", "reference.call", "helper"),
    (".tsx", "interface Widget { run(): void; } function helper() { return <div/>; } helper();", "definition.interface", "Widget", "reference.call", "helper"),
    (".js", "function helper() {} helper();", "definition.function", "helper", "reference.call", "helper"),
    (".jsx", "function helper() { return <div/>; } helper();", "definition.function", "helper", "reference.call", "helper"),
    (".sh", "helper() { return 0; }\nhelper", "definition.function", "helper", "reference.call", "helper"),
    (".c", "int helper(void) { return 1; } int main(void) { return helper(); }", "definition.function", "helper", "reference.call", "helper"),
    (".cpp", "class Widget { public: void run() {} }; void use(Widget& w) { w.run(); }", "definition.method", "run", "reference.call", "run"),
    (".css", ".card { color: red; } @keyframes pulse { from { opacity: 0; } }", "definition.selector", ".card", "definition.keyframes", "pulse"),
    (".html", "<main id='app'><h1>Welcome</h1></main>", "definition.id", "app", "definition.heading", "Welcome"),
    (".json", "{\"theme\": {\"color\": \"red\"}, \"items\": []}", "definition.key", "theme", "definition.key", "items"),
    (".razor", "@code { void Run() { Run(); } }", "definition.method", "Run", "reference.call", "Run"),
    (".swift", "class Box { func run() {} }\n", "definition.class", "Box", "definition.method", "run"),
    (".toml", "[server]\nport = 80\n", "definition.table", "server", "definition.key", "port")
};
var parser = new CodeParser();
foreach (var sample in samples)
{
    var language = Registered(sample.Extension);
    ParseResult result;
    try
    {
        result = parser.Parse(language, sample.Source);
    }
    catch (CodeParserException error)
    {
        Console.Error.WriteLine(error.Message);
        Environment.ExitCode = 1;
        return;
    }
    Require(!result.HasSyntaxErrors, $"Syntax errors for {language.Name}");
    Require(result.Captures.Any(c => c.Name == sample.DefinitionName && c.CaptureName == sample.DefinitionKind), $"Missing {sample.DefinitionKind} {sample.DefinitionName} for {language.Name}");
    Require(result.Captures.Any(c => c.Name == sample.SecondName && c.CaptureName == sample.SecondKind), $"Missing {sample.SecondKind} {sample.SecondName} for {language.Name}");
    Require(result.Captures.All(c => sample.Source[c.NameRange.Start.Offset..c.NameRange.End.Offset] == c.Name), $"Incorrect symbol range for {language.Name}");
    Require(parser.ParseSyntax(language, sample.Source + "\n<\n").Any(d => d.Kind == "ERROR"), $"Missing syntax feedback for {language.Name}");
}
var supplementSamples = new (string Extension, string Source, string DefinitionKind, string DefinitionName)[]
{
    (".cs", "public record Item(int Id); public struct Box {} public enum Mode { A } public delegate void Cb();", "definition.record", "Item"),
    (".ts", "export type Id = string; export enum Kind { A }", "definition.type", "Id"),
    (".tsx", "export type Props = { x: number }; export enum Theme { Dark }", "definition.enum", "Theme"),
    (".h", "#define LIMIT 32\n", "definition.macro", "LIMIT"),
    (".hpp", "namespace ui { using Id = int; }", "definition.namespace", "ui")
};
foreach (var sample in supplementSamples)
{
    var language = Registered(sample.Extension);
    var result = parser.Parse(language, sample.Source);
    Require(!result.HasSyntaxErrors, $"Syntax errors for {language.Name} supplement");
    Require(result.Captures.Any(c => c.Name == sample.DefinitionName && c.CaptureName == sample.DefinitionKind), $"Missing supplement definition for {language.Name}");
}
// Check the assemblies actually used, not just filenames or versions declared in the deps file.
var loaded = AppDomain.CurrentDomain.GetAssemblies();
var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
foreach (var item in expected.GetProperty("assemblies").EnumerateObject())
{
    var library = loaded.SingleOrDefault(a => a.GetName().Name == item.Name);
    Require(library != null, $"Assembly not loaded: {item.Name}");
    var expectedPath = Path.GetFullPath(item.Name + ".dll", AppContext.BaseDirectory);
    Require(Path.GetFullPath(library!.Location).Equals(expectedPath, pathComparison), $"Unexpected assembly origin: {library.Location}");
    Require(library.GetName().Version!.ToString() == item.Value.GetString() + ".0", $"Unexpected assembly version: {library.FullName}");
}
Console.WriteLine($"Isolated probe passed: all {definitions.Count} grammars, captures, diagnostics, embedded queries and supplements.");

static LanguageDefinition Registered(string extension) => LanguageRegistry.Default.FindByPath("sample" + extension)
    ?? throw new InvalidOperationException($"Missing grammar for {extension}");

static void Require(bool condition, string detail)
{
    if (!condition)
    {
        Console.Error.WriteLine(detail);
        Environment.Exit(1);
    }
}
'''


def require(condition, detail):
    if not condition:
        raise RuntimeError(detail)


def check_notice(product, relative):
    source = root / "src/CodeNinja" / relative
    require(source.is_file(), f"Missing source notice {relative}")
    require((product / relative).is_file(), f"Missing packaged notice {relative}")
    content = (product / relative).read_bytes()
    require(content and content == source.read_bytes(), f"Changed packaged notice {relative}")
    return content


def check_notices_and_queries(product):
    ledger = json.loads(check_notice(product, "CodeIntel/GrammarLicenses/provenance.json"))
    commits = {item["name"]: item["commit"] for item in ledger}
    expected = {"binding", "icu", "tree-sitter", *("tree-sitter-" + family for family in families)}
    require(len(ledger) == len(expected) and commits.keys() == expected, "Expected 18 distinct pinned grammar, core, ICU and runtime notices")
    require(commits["icu"] == commits["binding"], "ICU notice must come from the pinned managed runtime")
    for item in ledger:
        name = item["name"]
        require(item["licenseFile"] == name + "-LICENSE.txt" and f'/{item["commit"]}/' in item["url"], f"Incorrect notice origin for {name}")
        check_notice(product, "CodeIntel/GrammarLicenses/" + item["licenseFile"])
    local_license = product / "CodeIntel/Queries/LICENSE"
    require(local_license.is_file() and local_license.read_bytes() == (root / "LICENSE").read_bytes(), "Missing or changed CodeNinja query license")
    resources = {}
    composed = {}
    for family in families:
        relative = f"CodeIntel/Queries/{family}"
        directory = root / "src/CodeNinja" / relative
        provenance = json.loads(check_notice(product, relative + "/provenance.json"))
        require(provenance["bindingVersion"] == binding_version and provenance["bindingCommit"] == commits["binding"], f"Wrong binding pin for {family}")
        if family in upstream_families:
            check_notice(product, relative + "/LICENSE")
        query = (directory / "tags.scm").read_bytes()
        check_components(family, query, provenance["sources"], commits)
        resource = f"CodeNinja.CodeIntel.Queries.{family}"
        composed[family] = resources[resource + ".tags.scm"] = query.decode("utf-8")
        if family in supplement_families:
            supplement = (directory / "supplement.scm").read_bytes().decode("utf-8")
            resources[resource + ".supplement.scm"] = supplement
            composed[family] += "\n" + supplement
    return {"resources": resources, "composed": composed, "assemblies": assembly_versions}


def check_components(family, query, sources, commits):
    components = ("javascript", "typescript") if family == "typescript" else (family,)
    require(len(sources) == len(components), f"Wrong query component count for {family}")
    offset = 0
    for name, source in zip(components, sources):
        if offset:
            require(query[offset:offset + 1] == b"\n", f"Missing query composition separator for {family}")
            offset += 1
        commit = commits["tree-sitter-" + name]
        require(source["grammarCommit"] == commit and source["license"] == "MIT", f"Wrong query pin or license for {name}")
        if name in local_families:
            require(source.get("origin") == "CodeNinja" and query.startswith(b"; CodeNinja-authored"), f"Wrong local query origin for {name}")
        else:
            url = f"https://github.com/tree-sitter/tree-sitter-{name}/blob/{commit}/queries/tags.scm"
            license_file = "LICENSE" if name == family else f"../{name}/LICENSE"
            require("origin" not in source and source.get("url") == url and source.get("licenseFile") == license_file, f"Wrong upstream query origin for {name}")
        length = source["byteLength"]
        component = query[offset:offset + length]
        require(len(component) == length and hashlib.sha256(component).hexdigest() == source["sha256"], f"Changed pinned query component {family}/{name}")
        if name != family:
            require(component == (root / "src/CodeNinja/CodeIntel/Queries" / name / "tags.scm").read_bytes(), f"Wrong {name} component in {family}")
        offset += length
    require(offset == len(query), f"Extra bytes in pinned query {family}")


def check_package(package, path):
    names = package.namelist()
    require(len(names) == len(set(names)), "Duplicate package entries")
    nuspecs = [n for n in names if "/" not in n and n.endswith(".nuspec")]
    require(len(nuspecs) == 1, f"Expected one root .nuspec, found {nuspecs}")
    metadata = ET.fromstring(package.read(nuspecs[0])).find("{*}metadata")
    require(metadata is not None and metadata.findtext("{*}id") == "codeninja", "Expected the codeninja package")
    version = metadata.findtext("{*}version")
    require(version and path.name == f"codeninja.{version}.nupkg", f"Package filename doesn't match version {version}")
    require(not list(path.parent.glob(f"codeninja.*.{version}.nupkg")), "Unexpected sibling runtime packages; pack into an empty directory")
    types = metadata.findall("{*}packageTypes/{*}packageType")
    require([t.get("name") for t in types] == ["DotnetTool"], "Expected a portable DotnetTool package")
    for filename in ("CodeNinja.dll", "CodeNinja.deps.json", "CodeNinja.runtimeconfig.json", "DotnetToolSettings.xml"):
        require(prefix + filename in names and package.getinfo(prefix + filename).file_size, f"Missing packaged {prefix}{filename}")
    allowed = {prefix + name + ".dll" for name in assembly_versions}
    for name in names:
        require(not name.startswith("tools/") or name.startswith(prefix), f"Unexpected tool layout: {name}")
        leaf = name.rsplit("/", 1)[-1].lower().replace("-", "").replace("_", "")
        if leaf.startswith(("treesitter", "libtreesitter")) and (leaf.endswith((".dll", ".dylib", ".a", ".lib")) or ".so" in leaf):
            require(name in allowed, f"Unexpected native or unapproved tree-sitter asset: {name}")
    settings = ET.fromstring(package.read(prefix + "DotnetToolSettings.xml"))
    commands = settings.findall(".//{*}Command")
    require(not settings.findall(".//{*}RuntimeIdentifierPackage") and len(commands) == 1, "Expected one tool command and no RID pointer")
    command = commands[0]
    require(command.get("Name") == "codeninja" and command.get("EntryPoint") == "CodeNinja.dll" and command.get("Runner") == "dotnet", "Wrong tool command")
    return version


def check_dependencies(product, version):
    config = json.loads((product / "CodeNinja.runtimeconfig.json").read_bytes())
    properties = config.get("runtimeOptions", {}).get("configProperties", {})
    require(properties.get("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault") is False, "Expected reflection-based JSON disabled in CodeNinja.runtimeconfig.json")
    deps = json.loads((product / "CodeNinja.deps.json").read_bytes())
    framework = ".NETCoreApp,Version=v11.0"
    require(deps["runtimeTarget"]["name"] == framework and list(deps["targets"]) == [framework], "Expected a single portable .NET 11 target")
    target = deps["targets"][framework]
    app = target[f"CodeNinja/{version}"]
    expected = {f"{name}/{pin}" for name, pin in assembly_versions.items()}
    for entries in (target, deps["libraries"]):
        actual = {key for key in entries if key.lower().startswith(("treesitter", "tree-sitter", "codeninja.grammars/"))}
        require(actual == expected, f"Unexpected or missing managed dependencies: {sorted(actual ^ expected)}")
    for name, pin in assembly_versions.items():
        dll = name + ".dll"
        path = product / dll
        require(path.is_file() and path.stat().st_size, f"Missing packaged assembly {dll}")
        require(app["dependencies"].get(name) == pin, f"Missing or incorrect dependency on {name} {pin}")
        key = f"{name}/{pin}"
        kind = "package" if name in managed_packages else "project"
        require(deps["libraries"][key]["type"] == kind, f"Unexpected dependency origin for {key}")
        library = target[key]
        require(not library.get("runtimeTargets") and not library.get("native"), f"Unexpected native or RID assets for {key}")
        runtime = library.get("runtime", {})
        asset = f"lib/net10.0/{dll}" if kind == "package" else dll
        require(list(runtime) == [asset], f"Missing runtime entry {asset} for {key}")
        if kind == "package":
            require(runtime[asset].get("assemblyVersion") == pin + ".0" and runtime[asset].get("localPath", dll) == dll, f"Incorrect runtime metadata for {key}")


def build_probe(scratch, product, expected):
    project = scratch / "probe"
    project.mkdir()
    (project / "Probe.csproj").write_text(f'''<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
<ItemGroup><Reference Include="CodeNinja"><HintPath>../{prefix}CodeNinja.dll</HintPath><Private>false</Private></Reference></ItemGroup>
</Project>''')
    (project / "Program.cs").write_text(probe_source, encoding="utf-8")
    build = subprocess.run(["dotnet", "build", "Probe.csproj", "-o", str(scratch / "build"), "--nologo", "--verbosity", "quiet"],
                           cwd=project, capture_output=True, text=True)
    require(build.returncode == 0, "Isolated probe compilation failed: " + build.stdout + build.stderr)
    shutil.copyfile(scratch / "build/Probe.dll", product / "Probe.dll")
    (scratch / "expected.json").write_text(json.dumps(expected), encoding="utf-8")


def run_probe(product, scratch):
    probe = subprocess.run(["dotnet", "exec", "--depsfile", str(product / "CodeNinja.deps.json"),
                            "--runtimeconfig", str(product / "CodeNinja.runtimeconfig.json"),
                            str(product / "Probe.dll"), str(scratch / "expected.json")], cwd=product, capture_output=True, text=True)
    require(probe.returncode == 0, "Isolated packaged probe failed: " + probe.stdout + probe.stderr)
    print(probe.stdout.strip())


def expect_rejection(check, reason):
    try:
        check()
    except RuntimeError as error:
        require(reason in str(error), f"Unexpected negative probe failure: {error}")
    else:
        raise RuntimeError(f"Negative probe did not fail: {reason}")
    print(f"Negative probe passed: {reason}")


def negative_tests(product, scratch, version):
    # Mutate only the disposable extraction, running the same checks as above.
    assembly = product / "CodeNinja.dll"
    data = assembly.read_bytes()
    resource = b"CodeNinja.CodeIntel.Queries.c-sharp.supplement.scm"
    require(data.count(resource) == 1, "Expected one C# supplement name in CodeNinja.dll")
    assembly.write_bytes(data.replace(resource, resource.replace(b"supplement", b"supplemenX")))
    expect_rejection(lambda: run_probe(product, scratch), f"Missing embedded resource {resource.decode()}")
    assembly.write_bytes(data)

    grammar = "TreeSitter.Managed.Grammars.Toml"
    deps_path = product / "CodeNinja.deps.json"
    original = deps_path.read_bytes()
    deps = json.loads(original)
    target = deps["targets"][deps["runtimeTarget"]["name"]]
    del target[f"{grammar}/{binding_version}"]["runtime"]
    deps_path.write_text(json.dumps(deps), encoding="utf-8")
    expect_rejection(lambda: check_dependencies(product, version), f"Missing runtime entry lib/net10.0/{grammar}.dll")
    deps_path.write_bytes(original)
    (product / (grammar + ".dll")).unlink()
    expect_rejection(lambda: check_dependencies(product, version), f"Missing packaged assembly {grammar}.dll")
    expect_rejection(lambda: run_probe(product, scratch), "contract failed for TOML (grammar toml)")


def verify_package(path, test_missing_grammar):
    with tempfile.TemporaryDirectory(prefix="codeninja-r5-") as temp:
        scratch = Path(temp).resolve()
        with zipfile.ZipFile(path) as package:
            version = check_package(package, path)
            package.extractall(scratch)
        product = scratch / prefix
        check_dependencies(product, version)
        expected = check_notices_and_queries(product)
        build_probe(scratch, product, expected)
        run_probe(product, scratch)
        if test_missing_grammar:
            negative_tests(product, scratch, version)
    print(f"Verified {path.name}: portable tool, managed assemblies and versions, pinned queries and license notices.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path, help="Path to codeninja.<version>.nupkg")
    parser.add_argument("--test-missing-grammar", action="store_true", help="Also test rejection of missing grammar assets, metadata and embedded supplements")
    arguments = parser.parse_args()
    verify_package(arguments.package, arguments.test_missing_grammar)
