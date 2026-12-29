using System.Text.RegularExpressions;
using CodeNinja.Config;
using CodeNinja.Lsp;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Xunit.Abstractions;

namespace CodeNinja.Tests.Lsp;

/// <summary>
/// Real navigation with the built-in servers and selected optional presets. Each test is skipped when its server
/// is not on PATH (<c>. ~/.local/lsp/env.sh</c> puts the built-in servers there).
/// </summary>
[Collection("SequentialCli")]
public sealed class LspLiveTests(ITestOutputHelper output)
{
    [LspServerFact("clangd")]
    public Task ClangdPreset_NavigatesCpp() => CheckPresetAsync("clangd", "math.cpp",
        "int twice(int value) { return value * 2; }", "int answer() { return twice(21); }");

    [LspServerFact("sourcekit-lsp")]
    public Task SourceKitPreset_NavigatesSwift() => CheckPresetAsync("swift", "math.swift",
        "func twice(_ value: Int) -> Int { return value * 2 }", "func answer() -> Int { return twice(21) }");

    // Keep both functions in one document so navigation needs neither a build nor a workspace index.
    private async Task CheckPresetAsync(string serverId, string file, string declaration, string caller)
    {
        var directory = Directory.CreateTempSubdirectory("cn-lsp-live-");
        try
        {
            // Both servers resolve macOS's /var symlink in definition locations.
            string root = ProjectTrust.Canonical(directory.FullName);
            string path = Path.Combine(root, file);
            File.WriteAllText(path, $"{declaration}\n{caller}\n");
            await using var manager = new LspManager(root, LspPresetExamples.Load());
            Assert.Equal(serverId, manager.ServerFor(path)?.Id);
            var tool = new LspTool(manager).Create();

            string outline = await InvokeAsync(tool, "documentSymbol", path);
            output.WriteLine(outline);
            Assert.Contains($"{path}:1-1: function twice", outline);
            Assert.Contains($"{path}:2-2: function answer", outline);

            string hover = await InvokeAsync(tool, "hover", path, 2, "twice");
            output.WriteLine(hover);
            Assert.Contains("twice", hover);
            Assert.Contains("value", hover);

            string definition = await InvokeAsync(tool, "goToDefinition", path, 2, "twice");
            output.WriteLine(definition);
            int column = declaration.IndexOf("twice", StringComparison.Ordinal) + 1;
            Assert.Equal($"{path}:1:{column}: {declaration}", definition);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [LspServerFact("gopls")]
    public Task Gopls_NavigatesAcrossFiles() => CheckAsync(new()
        {
            ["go.mod"] = "module example.com/m\n\ngo 1.21\n",
            ["greet.go"] = "package main\n\n// Greet says hello.\nfunc Greet(name string) string {\n\treturn \"hello \" + name\n}\n",
            ["main.go"] = "package main\n\nimport \"fmt\"\n\nfunc main() {\n\tfmt.Println(Greet(\"x\"))\n}\n"
        },
        definitionFile: "greet.go", definitionLine: 4, useFile: "main.go", useLine: 6, symbol: "Greet", callerLine: 5, caller: "main");

    [LspServerFact("pyright-langserver")]
    public Task Pyright_NavigatesAcrossFiles() => CheckAsync(new()
        {
            ["greet.py"] = "def greet(name: str) -> str:\n    \"\"\"Says hello.\"\"\"\n    return \"hello \" + name\n",
            ["main.py"] = "from greet import greet\n\n\ndef main() -> None:\n    print(greet(\"x\"))\n"
        },
        definitionFile: "greet.py", definitionLine: 1, useFile: "main.py", useLine: 5, symbol: "greet", callerLine: 4, caller: "main");

    [LspServerFact("rust-analyzer", "cargo")]
    public Task RustAnalyzer_NavigatesAcrossFiles() => CheckAsync(new()
        {
            ["Cargo.toml"] = "[package]\nname = \"m\"\nversion = \"0.1.0\"\nedition = \"2021\"\n\n[dependencies]\n",
            ["src/greet.rs"] = "/// Says hello.\npub fn greet(name: &str) -> String {\n    format!(\"hello {name}\")\n}\n",
            // Outside a macro call: inside one, navigation needs the sysroot's macros, which an older toolchain may lack.
            ["src/main.rs"] = "mod greet;\n\nfn main() {\n    let s = greet::greet(\"x\");\n    println!(\"{s}\");\n}\n"
        },
        definitionFile: "src/greet.rs", definitionLine: 2, useFile: "src/main.rs", useLine: 4, symbol: "greet(", callerLine: 3, caller: "main");

    [LspServerFact("tsc")]
    public Task TypeScript_NavigatesAcrossFiles() => CheckAsync(new()
        {
            ["tsconfig.json"] = "{ \"compilerOptions\": { \"strict\": true, \"target\": \"es2022\", \"module\": \"nodenext\" }, \"include\": [\"*.ts\"] }\n",
            ["greet.ts"] = "/** Says hello. */\nexport function greet(name: string): string {\n  return \"hello \" + name;\n}\n",
            ["main.ts"] = "import { greet } from \"./greet.js\";\n\nexport function main(): void {\n  console.log(greet(\"x\"));\n}\n"
        },
        definitionFile: "greet.ts", definitionLine: 2, useFile: "main.ts", useLine: 4, symbol: "greet", callerLine: 3, caller: "main");

    [LspServerFact("csharp-ls")]
    public async Task CsharpLs_NavigatesAcrossFiles()
    {
        // On Windows a .NET 10 csharp-ls can bind to the installed 10 runtime and miss the only SDK (11).
        // Let it use this project's runtime for MSBuild discovery unless the caller chose a policy.
        const string key = "DOTNET_ROLL_FORWARD";
        string? previous = Environment.GetEnvironmentVariable(key);
        bool overrideRuntime = OperatingSystem.IsWindows() && string.IsNullOrEmpty(previous);
        try
        {
            if (overrideRuntime) Environment.SetEnvironmentVariable(key, "LatestMajor");
            await CheckCsharpAsync();
        }
        finally
        {
            if (overrideRuntime) Environment.SetEnvironmentVariable(key, previous);
        }
    }

    private Task CheckCsharpAsync() => CheckAsync(new()
        {
            ["m.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n    <TargetFramework>net11.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n",
            ["Greeter.cs"] = "namespace M;\n\n/// <summary>Says hello.</summary>\npublic static class Greeter\n{\n    public static string Greet(string name) => \"hello \" + name;\n}\n",
            ["Program.cs"] = "namespace M;\n\npublic static class Program\n{\n    public static void Main() => System.Console.WriteLine(Greeter.Greet(\"x\"));\n}\n"
        },
        definitionFile: "Greeter.cs", definitionLine: 6, useFile: "Program.cs", useLine: 5, symbol: "Greet(", callerLine: 5, caller: "Main");

    private async Task CheckAsync(Dictionary<string, string> files, string definitionFile, int definitionLine, string useFile,
        int useLine, string symbol, int callerLine, string caller)
    {
        string root = Directory.CreateTempSubdirectory("cn-lsp-live-").FullName;
        try
        {
            foreach (var (relative, text) in files)
            {
                string path = Path.Combine(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }

            string definitionPath = Path.GetFullPath(definitionFile, root);
            string usePath = Path.GetFullPath(useFile, root);
            string name = symbol.TrimEnd('(');
            await using var manager = new LspManager(root, new LspSettings(Timeout: 120));
            var tool = new LspTool(manager).Create();

            string definition = await InvokeAsync(tool, "goToDefinition", usePath, useLine, symbol);
            output.WriteLine(definition);
            Assert.Matches($"^{Regex.Escape(definitionPath)}:{definitionLine}:\\d+: .*{Regex.Escape(name)}", definition);

            string references = await InvokeAsync(tool, "findReferences", definitionPath, definitionLine, symbol);
            output.WriteLine(references);
            string[] lines = references.Split('\n');
            string prefix = Regex.Escape(root + Path.DirectorySeparatorChar);
            Assert.All(lines, line => Assert.Matches($"^{prefix}\\S+:\\d+:\\d+: \\S.*$", line));
            Assert.Contains(lines, line => line.StartsWith($"{definitionPath}:{definitionLine}:", StringComparison.Ordinal));
            Assert.Contains(lines, line => line.StartsWith($"{usePath}:{useLine}:", StringComparison.Ordinal) && line.Contains(name));

            string hover = await InvokeAsync(tool, "hover", definitionPath, definitionLine, symbol);
            output.WriteLine(hover);
            Assert.False(hover.StartsWith("error:", StringComparison.Ordinal), hover);
            Assert.False(hover.StartsWith("No hover information", StringComparison.Ordinal), hover);
            Assert.Contains(name, hover);

            string outline = await InvokeAsync(tool, "documentSymbol", definitionPath);
            output.WriteLine(outline);
            Assert.Matches($"(?m)^\\s*{Regex.Escape(definitionPath)}:\\d+-\\d+: \\w+ .*{Regex.Escape(name)}", outline);

            // The other operations, each unless the server lacks the capability.
            var query = new Dictionary<string, object?> { ["operation"] = "workspaceSymbol", ["file_path"] = definitionPath, ["query"] = name };
            string symbols = (string)(await tool.InvokeAsync(new AIFunctionArguments(query)))!;
            output.WriteLine(symbols);
            if (!Unsupported(symbols, "workspaceSymbol"))
                Assert.Contains(symbols.Split('\n'), line => line.StartsWith($"{definitionPath}:", StringComparison.Ordinal) && line.Contains(name));

            string incoming = await InvokeAsync(tool, "incomingCalls", definitionPath, definitionLine, symbol);
            output.WriteLine(incoming);
            if (!Unsupported(incoming, "incomingCalls"))
                Assert.Contains(incoming.Split('\n'), line => line.StartsWith($"{usePath}:{useLine}:", StringComparison.Ordinal) && line.Contains(caller));

            string outgoing = await InvokeAsync(tool, "outgoingCalls", usePath, callerLine, caller);
            output.WriteLine(outgoing);
            if (manager.ServerFor(usePath)?.Id == "csharp" && await HasEmptyOutgoingStubAsync())
                Assert.Equal($"No outgoing calls found at {usePath}:5:24", outgoing);
            else if (!Unsupported(outgoing, "outgoingCalls"))
                Assert.Contains(outgoing.Split('\n'), line => line.StartsWith($"{definitionPath}:", StringComparison.Ordinal) && line.Contains(name));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // csharp-ls 0.22.0 advertises call hierarchy, but its outgoingCalls handler always returns Ok None.
    // Require a real outgoing cross-file result for all other versions, including unrecognized versions.
    private static async Task<bool> HasEmptyOutgoingStubAsync()
    {
        string? path = ExecutableSearch.FindOnPath("csharp-ls", tryPathExtensions: true);
        if (path is null) return false;
        var version = await ProcessRunner.RunAsync(new(path, "--version"), new(Timeout: TimeSpan.FromSeconds(10)));
        return version.ExitCode == 0 && version.StandardOutput.Trim() == "csharp-ls, 0.22.0.0";
    }

    /// <summary>Whether the server answered that it lacks the operation's capability; any other error fails.</summary>
    private static bool Unsupported(string result, string operation)
    {
        if (result.StartsWith("error: ", StringComparison.Ordinal) && result.EndsWith($" does not support {operation}", StringComparison.Ordinal)) return true;
        Assert.False(result.StartsWith("error:", StringComparison.Ordinal), result);
        return false;
    }

    private static async Task<string> InvokeAsync(AIFunction tool, string operation, string path, int? line = null, string? symbol = null)
    {
        var args = new Dictionary<string, object?> { ["operation"] = operation, ["file_path"] = path };
        if (line is not null) args["line"] = line;
        if (symbol is not null) args["symbol"] = symbol;
        return (string)(await tool.InvokeAsync(new AIFunctionArguments(args)))!;
    }
}
