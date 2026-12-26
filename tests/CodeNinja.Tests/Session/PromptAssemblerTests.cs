using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Prompts;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Session;

/// <summary>
/// The stable prefix: its six parts in order with a hash each, the instruction files it loads, the variant resolved
/// through the prompt library, and shipped variants that name only real tools.
/// </summary>
public class PromptAssemblerTests
{
    [Fact]
    public void AllSixPartsJoinInOrder_AndTheProjectRootHasItsOwnHash()
    {
        var parts = new PrefixParts("variant", "instructions", "map", "catalog", "type", "root");
        var prefix = PromptAssembler.BuildStablePrefix(parts);
        Assert.Equal(ChatRole.System, prefix.Role);
        Assert.Equal("variant\n\nroot\n\ntype\n\ninstructions\n\ncatalog\n\nmap", prefix.Text);
        // Empty parts are skipped; the catalog goes before the map, which is the final optional part.
        Assert.Equal("root", PromptAssembler.BuildStablePrefix(new PrefixParts("", "", ProjectRoot: "root")).Text);
        Assert.Equal("variant\n\ntype", PromptAssembler.BuildStablePrefix(new PrefixParts("variant", "", TypePrompt: "type")).Text);
        Assert.Equal("variant\n\ninstructions\n\ncatalog", PromptAssembler.BuildStablePrefix(parts with { RepoMap = "", TypePrompt = "", ProjectRoot = "" }).Text);
        Assert.Equal("map", PromptAssembler.BuildStablePrefix(new PrefixParts("", "", "map")).Text);

        // Each part has its own hash.
        var hashes = PrefixHashes.Compute([], parts);
        Assert.Equal(["projectRoot"], PrefixHashes.Compute([], parts with { ProjectRoot = "" }).ChangedParts(hashes));
        Assert.Equal(["catalog"], PrefixHashes.Compute([], parts with { Catalog = "" }).ChangedParts(hashes));
        Assert.Equal(["repoMap"], PrefixHashes.Compute([], parts with { RepoMap = "" }).ChangedParts(hashes));
        Assert.Equal(["variant", "projectRoot", "typePrompt"],
            PrefixHashes.Compute([], parts with { Variant = "v2", ProjectRoot = "r2", TypePrompt = "t2" }).ChangedParts(hashes));
        Assert.Equal(["tools", "instructions"],
            PrefixHashes.Compute([AIFunctionFactory.Create((string path) => path, "Read")], parts with { Instructions = "i2" })
                .ChangedParts(hashes));

        // The hashes survive the session file's JSON.
        var json = hashes.ToJson();
        Assert.Equal(["tools", "variant", "projectRoot", "typePrompt", "instructions", "catalog", "repoMap"], json.Select(p => p.Key));
        Assert.Equal(hashes, PrefixHashes.FromJson(System.Text.Json.JsonSerializer.SerializeToElement(json, TestJson.Options)));
    }

    [Fact]
    public void BuildStablePrefix_LoadsProjectAgentsThenUserClaude_AndSkipsProjectClaudeWhenAgentsExists()
    {
        string root = Directory.CreateTempSubdirectory("prompt_test_").FullName;
        string project = Path.Combine(root, "project");
        string home = Path.Combine(root, "home");
        Directory.CreateDirectory(Path.Combine(project, "subdir"));
        Directory.CreateDirectory(Path.Combine(home, ".claude"));
        try
        {
            var prompts = new PromptLibrary(Path.Combine(root, "user-prompts"), Path.Combine(project, ".codeninja", "prompts"));
            Directory.CreateDirectory(Path.Combine(root, "user-prompts"));
            File.WriteAllText(Path.Combine(root, "user-prompts", "deepseek.md"), "VARIANT TEXT");
            var profile = new Profile(Model: "deepseek-flash", PromptVariant: "deepseek");
            string Text() => PromptAssembler.BuildStablePrefix(PromptAssembler.BuildPrefixParts(project, profile, home, prompts: prompts)).Text;

            // Only CLAUDE.md: it is loaded.
            File.WriteAllText(Path.Combine(project, "CLAUDE.md"), "# Project Claude Guidelines");
            Assert.Contains("Project Claude Guidelines", Text());

            File.WriteAllText(Path.Combine(project, "AGENTS.md"), "# Project Agents Rules");
            File.WriteAllText(Path.Combine(home, ".claude", "CLAUDE.md"), "# User Global Preferences");
            File.WriteAllText(Path.Combine(project, "subdir", "AGENTS.md"), "# Nested AGENTS.md");
            File.WriteAllText(Path.Combine(project, "subdir", "CLAUDE.md"), "# Nested CLAUDE.md");
            string text = Text();

            // AGENTS.md and the user CLAUDE.md are present; the project CLAUDE.md is only a fallback for a project
            // without AGENTS.md, so it is not loaded beside it (the two commonly carry the same text). Nested files never load.
            Assert.DoesNotContain("Project Claude Guidelines", text);
            Assert.DoesNotContain("Nested", text);
            int variant = text.IndexOf("VARIANT TEXT", StringComparison.Ordinal);
            int agents = text.IndexOf("Project Agents Rules", StringComparison.Ordinal);
            int user = text.IndexOf("User Global Preferences", StringComparison.Ordinal);
            Assert.True(variant == 0 && variant < agents && agents < user, text);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Variant_ResolvesThroughTheLibrary_FreshOnEveryBuild_AndOnlyTheShippedTextWithoutOne()
    {
        string root = Directory.CreateTempSubdirectory("prompt_library_").FullName;
        try
        {
            string project = Path.Combine(root, "project");
            string user = Path.Combine(root, "user-prompts");
            string home = Path.Combine(root, "home");
            Directory.CreateDirectory(project);
            Directory.CreateDirectory(user);
            var prompts = new PromptLibrary(user, Path.Combine(project, ".codeninja", "prompts"));
            var glm = new Profile(Model: "m", PromptVariant: "glm");
            string shipped = PromptAssembler.ResolveVariant(glm);

            Assert.NotEmpty(shipped);
            Assert.Equal(shipped, PromptAssembler.BuildPrefixParts(project, glm, home, prompts: prompts).Variant);

            // An edited user copy, trimmed, starts the prefix.
            File.WriteAllText(Path.Combine(user, "glm.md"), "\n  EDITED USER GLM\n\n");
            Assert.StartsWith("EDITED USER GLM\n\n",
                PromptAssembler.BuildStablePrefix(PromptAssembler.BuildPrefixParts(project, glm, home, prompts: prompts)).Text);

            // A project copy overrides it.
            Directory.CreateDirectory(Path.Combine(project, ".codeninja", "prompts"));
            File.WriteAllText(Path.Combine(project, ".codeninja", "prompts", "glm.md"), "PROJECT GLM");
            Assert.Equal("PROJECT GLM", PromptAssembler.BuildPrefixParts(project, glm, home, prompts: prompts).Variant);

            // A new variant from the user folder; a PowerShell session names its shell only where `Bash` is backticked.
            File.WriteAllText(Path.Combine(user, "gpt.md"), "Use `Bash` for commands, not `bash`; plain Bash stays.\n");
            Assert.Equal("Use `Bash` for commands, not `bash`; plain Bash stays.",
                PromptAssembler.ResolveVariant(glm with { PromptVariant = "gpt" }, prompts));
            Assert.Equal("Use `PowerShell` for commands, not `bash`; plain Bash stays.",
                PromptAssembler.BuildPrefixParts(project, glm with { PromptVariant = "gpt" }, home, prompts: prompts, shellTool: "PowerShell").Variant);

            // Without a library, no folder is read.
            Assert.Equal(shipped, PromptAssembler.BuildPrefixParts(project, glm, home).Variant);
            Assert.Throws<UnknownPromptException>(() => PromptAssembler.BuildPrefixParts(project, glm with { PromptVariant = "gpt" }, home));

            var unknown = Assert.Throws<UnknownPromptException>(() =>
                PromptAssembler.BuildPrefixParts(project, glm with { PromptVariant = "nosuch" }, home, prompts: prompts));
            Assert.Contains("nosuch.md", unknown.Message);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static readonly HashSet<string> KnownToolNames =
        ["Bash", "Read", "Grep", "Glob", "Search", "Symbols", "LSP", "Write", "Edit", "Delete", "Skill", "Agent", "ChatPost", "ChatRead", "RequestInput"];

    public static TheoryData<string> ShippedNames => new(PromptVariants.ShippedNames);

    [Theory]
    [MemberData(nameof(ShippedNames))]
    public void ShippedPromptVariants_NameOnlyRealTools(string variant)
    {
        string text = PromptAssembler.ResolveVariant(new Profile(Model: "m", PromptVariant: variant));

        // Every backticked tool-like name (PascalCase identifier, or an mcp__ name) must be a real tool.
        var mentioned = System.Text.RegularExpressions.Regex.Matches(text, "`([^`]+)`")
            .Select(m => m.Groups[1].Value)
            .Where(v => System.Text.RegularExpressions.Regex.IsMatch(v, "^[A-Z][A-Za-z]+$") || v.StartsWith("mcp__", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(mentioned);
        Assert.All(mentioned, name => Assert.True(
            KnownToolNames.Contains(name) || name == "mcp__<server>__<tool>",
            $"Prompt variant '{variant}' mentions unknown tool '{name}'"));

        // The built-in set is the real one.
        var builtIn = CodeNinja.Tools.BuiltInTools.Create(Path.GetTempPath(), DefaultSettings.Get())
            .Select(t => t.Name).ToHashSet();
        Assert.Subset(KnownToolNames, builtIn);
        string[] sessionTools = ["Skill", "Agent", CodeNinja.Cli.ChatTools.PostName, CodeNinja.Cli.ChatTools.ReadName, CodeNinja.Tools.RequestInputTool.Name];
        Assert.Subset(builtIn.Concat(sessionTools).ToHashSet(), KnownToolNames);
        Assert.All(sessionTools, name => Assert.Contains(name, mentioned));

        // Names models commonly hallucinate never appear.
        foreach (string foreign in new[] { "str_replace", "apply_patch", "ApplyPatch", "MultiEdit", "TodoWrite", "WebFetch", "LS" })
        {
            Assert.DoesNotContain("`" + foreign + "`", text);
        }
    }
}
