using CodeNinja.Config;
using CodeNinja.Prompts;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Session;

public class PromptAssemblerTests
{
    [Fact]
    public void CatalogGoesBetweenInstructionsAndMapAndHasItsOwnHash()
    {
        var parts = new PrefixParts("variant", "instructions", "map", "catalog");
        Assert.Equal("variant\n\ninstructions\n\ncatalog\n\nmap", PromptAssembler.BuildStablePrefix(parts).Text);
        Assert.Equal("catalog", PromptAssembler.BuildStablePrefix(new PrefixParts("", "", Catalog: "catalog")).Text);
        var before = PrefixHashes.Compute([], parts.Variant, parts.Instructions, parts.RepoMap);
        var after = PrefixHashes.Compute([], parts.Variant, parts.Instructions, parts.RepoMap, parts.Catalog);
        Assert.Equal(PrefixHashes.Hash(parts.Catalog), after.Catalog);
        Assert.Equal(["catalog"], before.ChangedParts(after));
        Assert.Equal(after, PrefixHashes.FromJson(System.Text.Json.JsonSerializer.SerializeToElement(after.ToJson())));
    }

    [Fact]
    public void RepoMapIsTheFinalOptionalPartAndHasItsOwnHash()
    {
        var parts = new PrefixParts("variant", "instructions", "Repository map\nsource.py:1:5: function Target\n");
        var prefix = PromptAssembler.BuildStablePrefix(parts);
        Assert.Equal(ChatRole.System, prefix.Role);
        Assert.Equal("variant\n\ninstructions\n\n" + parts.RepoMap, prefix.Text);
        var before = PrefixHashes.Compute([], parts.Variant, parts.Instructions);
        var after = PrefixHashes.Compute([], parts.Variant, parts.Instructions, parts.RepoMap);
        Assert.Equal(PrefixHashes.Hash(parts.RepoMap), after.RepoMap);
        Assert.Equal(["repoMap"], before.ChangedParts(after));
        Assert.Equal("variant\n\ninstructions", PromptAssembler.BuildStablePrefix(parts with { RepoMap = "" }).Text);
        Assert.Equal(parts.RepoMap, PromptAssembler.BuildStablePrefix(new PrefixParts("", "", parts.RepoMap)).Text);
    }

    private static string RootLine(string root) =>
        "The project root is `" + root + "`. `Read`, `Edit`, `Write`, `Delete` and `Symbols` take an absolute `file_path`; " +
        "for a project file, that is a path under this root. Never pass a relative path.";

    [Fact]
    public void ProjectRootLine_IsExact_ComesDirectlyAfterTheVariant_AndIgnoresATrailingSeparator()
    {
        string tempProject = Directory.CreateTempSubdirectory("prompt_root_").FullName;
        string emptyHome = Path.Combine(tempProject, "no-home");
        try
        {
            var profile = new Profile(
                ModelId: "glm-5.3",
                Provider: new ProviderSettings("https://example.com", "key"),
                Protocol: "chat-completions",
                PromptVariant: "glm");

            var parts = PromptAssembler.BuildPrefixParts(tempProject, profile, emptyHome);
            Assert.Equal(RootLine(tempProject), parts.ProjectRoot);
            Assert.Equal(parts, PromptAssembler.BuildPrefixParts(tempProject + Path.DirectorySeparatorChar, profile, emptyHome));

            // Variant, a blank line, the root line, a blank line, then the rest.
            File.WriteAllText(Path.Combine(tempProject, "AGENTS.md"), "PROJECT INSTRUCTIONS");
            string text = PromptAssembler.BuildStablePrefix(tempProject, profile, emptyHome).Text;
            Assert.Equal(PromptVariants.GetVariant("glm").Trim() + "\n\n" + RootLine(tempProject) + "\n\nPROJECT INSTRUCTIONS", text);
            Assert.Single(text.Split(RootLine(tempProject)).Skip(1));
        }
        finally
        {
            Directory.Delete(tempProject, true);
        }
    }

    [Fact]
    public void AllSixPartsJoinInOrder_AndTheProjectRootHasItsOwnHash()
    {
        var parts = new PrefixParts("variant", "instructions", "map", "catalog", "type", "root");
        Assert.Equal("variant\n\nroot\n\ntype\n\ninstructions\n\ncatalog\n\nmap", PromptAssembler.BuildStablePrefix(parts).Text);
        Assert.Equal("root", PromptAssembler.BuildStablePrefix(new PrefixParts("", "", ProjectRoot: "root")).Text);
        Assert.Equal("variant\n\ntype", PromptAssembler.BuildStablePrefix(new PrefixParts("variant", "", TypePrompt: "type")).Text);

        // The PrefixParts overload hashes every part.
        var hashes = PrefixHashes.Compute([], parts);
        Assert.Equal(PrefixHashes.Compute([], "variant", "instructions", "map", "catalog", "type", "root"), hashes);
        Assert.Equal(PrefixHashes.Hash("root"), hashes.ProjectRoot);
        Assert.Equal(PrefixHashes.Hash("type"), hashes.TypePrompt);

        var withoutRoot = PrefixHashes.Compute([], parts with { ProjectRoot = "" });
        Assert.Equal(PrefixHashes.EmptyHash, withoutRoot.ProjectRoot);
        Assert.Equal(["projectRoot"], withoutRoot.ChangedParts(hashes));
        Assert.Equal(["variant", "projectRoot", "typePrompt"],
            PrefixHashes.Compute([], parts with { Variant = "v2", ProjectRoot = "r2", TypePrompt = "t2" }).ChangedParts(hashes));

        var json = hashes.ToJson();
        Assert.Equal(["tools", "variant", "projectRoot", "typePrompt", "instructions", "catalog", "repoMap"], json.Select(p => p.Key));
        Assert.Equal(hashes, PrefixHashes.FromJson(System.Text.Json.JsonSerializer.SerializeToElement(json)));
    }

    [Fact]
    public void FromJson_MissingProjectRootReadsAsEmptyHash_NonStringThrows_OtherPartsStayRequired()
    {
        var hashes = PrefixHashes.Compute([], new PrefixParts("variant", "instructions", ProjectRoot: "root"));

        var old = hashes.ToJson();
        Assert.True(old.Remove("projectRoot"));
        var read = PrefixHashes.FromJson(System.Text.Json.JsonSerializer.SerializeToElement(old));
        Assert.Equal(hashes with { ProjectRoot = PrefixHashes.EmptyHash }, read);
        Assert.Equal(["projectRoot"], read.ChangedParts(hashes));

        foreach (var malformed in new System.Text.Json.Nodes.JsonNode?[] { 5, null })
        {
            var json = hashes.ToJson();
            json["projectRoot"] = malformed;
            Assert.Throws<FormatException>(() => PrefixHashes.FromJson(System.Text.Json.JsonSerializer.SerializeToElement(json)));
        }

        var noCatalog = hashes.ToJson();
        Assert.True(noCatalog.Remove("catalog"));
        Assert.Throws<FormatException>(() => PrefixHashes.FromJson(System.Text.Json.JsonSerializer.SerializeToElement(noCatalog)));
    }

    [Fact]
    public void BuildStablePrefix_ContainsPromptVariant_StrictToolRules_AndLanguageDirective()
    {
        string tempProject = Path.Combine(Path.GetTempPath(), "prompt_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempProject);

        try
        {
            var profile = new Profile(
                ModelId: "glm-5.3",
                Provider: new ProviderSettings("https://example.com", "key"),
                Protocol: "chat-completions",
                PromptVariant: "glm"
            );

            var systemMessage = PromptAssembler.BuildStablePrefix(tempProject, profile);

            Assert.Equal(ChatRole.System, systemMessage.Role);
            Assert.Contains("Strict tool rules", systemMessage.Text);
            Assert.Contains(LanguageDirective, systemMessage.Text);
        }
        finally
        {
            Directory.Delete(tempProject, true);
        }
    }

    [Fact]
    public void BuildStablePrefix_WithOnlyProjectClaude_LoadsItInsteadOfAgents()
    {
        string tempProject = Path.Combine(Path.GetTempPath(), "prompt_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempProject);

        try
        {
            File.WriteAllText(Path.Combine(tempProject, "CLAUDE.md"), "# Project Claude Guidelines\nGuideline A: Be concise.");

            var profile = new Profile(
                ModelId: "deepseek-flash",
                Provider: new ProviderSettings("https://example.com", "key"),
                Protocol: "chat-completions",
                PromptVariant: "deepseek"
            );

            var systemMessage = PromptAssembler.BuildStablePrefix(tempProject, profile, tempProject);

            Assert.Contains("Project Claude Guidelines", systemMessage.Text);
        }
        finally
        {
            Directory.Delete(tempProject, true);
        }
    }

    [Fact]
    public void BuildStablePrefix_LoadsProjectAgentsThenUserClaude_AndSkipsProjectClaudeWhenAgentsExists()
    {
        string tempProject = Path.Combine(Path.GetTempPath(), "prompt_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempProject);
        string tempUserHome = Path.Combine(Path.GetTempPath(), "user_home_" + Guid.NewGuid().ToString("N"));
        string userClaudeDir = Path.Combine(tempUserHome, ".claude");
        Directory.CreateDirectory(userClaudeDir);

        try
        {
            File.WriteAllText(Path.Combine(tempProject, "AGENTS.md"), "# Project Agents Rules\nRule 1: Always write tests.");
            File.WriteAllText(Path.Combine(tempProject, "CLAUDE.md"), "# Project Claude Guidelines\nGuideline A: Be concise.");
            File.WriteAllText(Path.Combine(userClaudeDir, "CLAUDE.md"), "# User Global Preferences\nPref X: Dark mode comments.");

            var profile = new Profile(
                ModelId: "deepseek-flash",
                Provider: new ProviderSettings("https://example.com", "key"),
                Protocol: "chat-completions",
                PromptVariant: "deepseek"
            );

            var systemMessage = PromptAssembler.BuildStablePrefix(tempProject, profile, tempUserHome);

            Assert.Equal(ChatRole.System, systemMessage.Role);
            string text = systemMessage.Text!;

            // AGENTS.md and the user CLAUDE.md are present; the project CLAUDE.md is only a fallback for a project
            // without AGENTS.md, so it is not loaded beside it (the two commonly carry the same text)
            Assert.Contains("Project Agents Rules", text);
            Assert.DoesNotContain("Project Claude Guidelines", text);
            Assert.Contains("User Global Preferences", text);

            // Verify order: Variant -> AGENTS.md -> user CLAUDE.md
            int variantIdx = text.IndexOf("Strict tool rules");
            int agentsIdx = text.IndexOf("Project Agents Rules");
            int userClaudeIdx = text.IndexOf("User Global Preferences");

            Assert.True(variantIdx >= 0, "Variant must be present");
            Assert.True(variantIdx < agentsIdx, "Variant must precede AGENTS.md");
            Assert.True(agentsIdx < userClaudeIdx, "AGENTS.md must precede user CLAUDE.md");
        }
        finally
        {
            Directory.Delete(tempProject, true);
            Directory.Delete(tempUserHome, true);
        }
    }

    [Fact]
    public void BuildStablePrefix_ExcludesNestedInstructionFiles_InSubdirectories()
    {
        string tempProject = Path.Combine(Path.GetTempPath(), "prompt_test_" + Guid.NewGuid().ToString("N"));
        string subDir = Path.Combine(tempProject, "subdir");
        Directory.CreateDirectory(subDir);

        try
        {
            File.WriteAllText(Path.Combine(tempProject, "AGENTS.md"), "# Root AGENTS.md");
            File.WriteAllText(Path.Combine(subDir, "AGENTS.md"), "# Nested AGENTS.md Should Be Ignored");
            File.WriteAllText(Path.Combine(subDir, "CLAUDE.md"), "# Nested CLAUDE.md Should Be Ignored");

            var profile = new Profile(
                ModelId: "qwen3.8",
                Provider: new ProviderSettings("https://example.com", "key"),
                Protocol: "chat-completions",
                PromptVariant: "qwen"
            );

            var systemMessage = PromptAssembler.BuildStablePrefix(tempProject, profile);

            Assert.Contains("# Root AGENTS.md", systemMessage.Text);
            Assert.DoesNotContain("Nested AGENTS.md Should Be Ignored", systemMessage.Text);
            Assert.DoesNotContain("Nested CLAUDE.md Should Be Ignored", systemMessage.Text);
        }
        finally
        {
            Directory.Delete(tempProject, true);
        }
    }

    private const string LanguageDirective = "Respond, and write code comments, in the user's language; English by default.";

    /// <summary>Tool names a variant may mention: the built-in set plus <c>Skill</c> and <c>Agent</c>.</summary>
    private static readonly HashSet<string> KnownToolNames =
        ["Bash", "Read", "Grep", "Glob", "Search", "Symbols", "Write", "Edit", "Delete", "Skill", "Agent"];

    private static readonly string[] VariantNames = ["glm", "deepseek", "kimi", "qwen", "openai", "claude", "default"];

    public static TheoryData<string> Variants => new(VariantNames);

    public static TheoryData<string> ShippedNames => new(PromptVariants.ShippedNames);

    private const string TerseRule = "- Be terse: don't restate the request, the context or tool results; say only what you did, found or need.";

    [Fact]
    public void Variants_CoverEveryShippedName()
    {
        Assert.Equal(PromptVariants.ShippedNames, VariantNames.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(ShippedNames))]
    public void ShippedPromptVariants_CarryTheTerseRule_UnderResponseStyle_BetweenTheToolRulesAndTheLanguage(string variant)
    {
        string text = PromptVariants.GetVariant(variant).ReplaceLineEndings("\n");

        Assert.Contains("\n\nResponse style:\n\n" + TerseRule + "\n\nResponse language:\n", text);
        Assert.Single(text.Split(TerseRule).Skip(1));
        Assert.True(text.IndexOf("Strict tool rules:", StringComparison.Ordinal) < text.IndexOf("Response style:", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void ShippedPromptVariants_AreShort_StateStrictToolRules_AndResponseLanguageDirective(string variant)
    {
        string text = PromptVariants.GetVariant(variant);

        Assert.False(string.IsNullOrWhiteSpace(text));
        int lines = text.TrimEnd().Split('\n').Length;
        Assert.True(lines <= 25, $"Prompt variant '{variant}' must be at most 25 lines, but has {lines}");
        Assert.Contains("Strict tool rules", text);
        Assert.Contains(LanguageDirective, text);
        Assert.Contains("`Edit`", text);
        Assert.Contains("`old_string`", text);
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void ShippedPromptVariants_NameOnlyRealTools(string variant)
    {
        string text = PromptVariants.GetVariant(variant);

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
        var builtIn = CodeNinja.Tools.BuiltInTools.Create(Path.GetTempPath(), CodeNinja.Config.BuiltInProfiles.GetDefaultSettings())
            .Select(t => t.Name).ToHashSet();
        Assert.Subset(KnownToolNames, builtIn);
        Assert.Subset(builtIn.Concat(["Skill", "Agent"]).ToHashSet(), KnownToolNames);

        // Names models commonly hallucinate never appear.
        foreach (string foreign in new[] { "str_replace", "apply_patch", "ApplyPatch", "MultiEdit", "TodoWrite", "WebFetch", "LS" })
        {
            Assert.DoesNotContain("`" + foreign + "`", text);
        }
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void ShippedPromptVariants_LeaveTheProjectRootToThePrefix(string variant)
    {
        Assert.DoesNotContain("learn the project root", PromptVariants.GetVariant(variant));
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
            var glm = new Profile(ModelId: "m", PromptVariant: "glm");
            string shipped = PromptVariants.GetVariant("glm").Trim();

            Assert.Equal(shipped, PromptAssembler.BuildPrefixParts(project, glm, home, prompts: prompts).Variant);

            // An edited user copy, trimmed, starts the prefix.
            File.WriteAllText(Path.Combine(user, "glm.md"), "\n  EDITED USER GLM\n\n");
            Assert.StartsWith("EDITED USER GLM\n\n", PromptAssembler.BuildStablePrefix(project, glm, home, prompts: prompts).Text);

            // A project copy overrides it.
            Directory.CreateDirectory(Path.Combine(project, ".codeninja", "prompts"));
            File.WriteAllText(Path.Combine(project, ".codeninja", "prompts", "glm.md"), "PROJECT GLM");
            Assert.Equal("PROJECT GLM", PromptAssembler.BuildPrefixParts(project, glm, home, prompts: prompts).Variant);

            // A new variant from the user folder.
            File.WriteAllText(Path.Combine(user, "gpt.md"), "GPT PROMPT\n");
            Assert.Equal("GPT PROMPT", PromptAssembler.ResolveVariant(glm with { PromptVariant = "gpt" }, prompts));

            // Without a library, no folder is read.
            Assert.Equal(shipped, PromptAssembler.BuildPrefixParts(project, glm, home).Variant);
            Assert.Throws<UnknownPromptException>(() => PromptAssembler.BuildPrefixParts(project, glm with { PromptVariant = "gpt" }, home));

            var unknown = Assert.Throws<UnknownPromptException>(() =>
                PromptAssembler.BuildPrefixParts(project, glm with { PromptVariant = "nosuch" }, home, prompts: prompts));
            Assert.Contains($"no nosuch.md in {Path.Combine(project, ".codeninja", "prompts")} or {user}", unknown.Message);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void PowerShellSession_NamesPowerShellWhereTheShippedPromptNamesBash(string variant)
    {
        var profile = new Profile(ModelId: "m", PromptVariant: variant);
        string shipped = PromptVariants.GetVariant(variant).Trim();
        string home = Path.Combine(Path.GetTempPath(), "cn-no-home-" + Guid.NewGuid().ToString("N"));

        string powerShell = PromptAssembler.ResolveVariant(profile, shellTool: "PowerShell");

        Assert.Contains("`Bash`", shipped);
        Assert.Equal(shipped.Replace("`Bash`", "`PowerShell`", StringComparison.Ordinal), powerShell);
        Assert.DoesNotContain("`Bash`", powerShell);
        Assert.Equal(shipped, PromptAssembler.ResolveVariant(profile));
        Assert.Equal(shipped, PromptAssembler.ResolveVariant(profile, shellTool: "Bash"));
        Assert.Equal(powerShell, PromptAssembler.BuildPrefixParts("/tmp", profile, home, shellTool: "PowerShell").Variant);
    }

    [Fact]
    public void PowerShellSession_ReplacesOnlyBacktickedBash_InUserCopiesToo()
    {
        string root = Directory.CreateTempSubdirectory("prompt_shell_").FullName;
        try
        {
            var prompts = new PromptLibrary(root, Path.Combine(root, "project-prompts"));
            File.WriteAllText(Path.Combine(root, "glm.md"), "Use `Bash` for commands, not `bash`; plain Bash stays.");

            Assert.Equal("Use `PowerShell` for commands, not `bash`; plain Bash stays.",
                PromptAssembler.ResolveVariant(new Profile(ModelId: "m", PromptVariant: "glm"), prompts, "PowerShell"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void UnknownPromptVariant_Throws()
    {
        Assert.Throws<UnknownPromptException>(() => PromptVariants.GetVariant("no-such-variant-" + Guid.NewGuid().ToString("N")));
    }

    [Theory]
    [InlineData("glm", "Keep reasoning and answers in English unless the user writes in another language; never drift into Chinese on your own.")]
    [InlineData("kimi", "Tool calls go in the tool-call field, never inside reasoning or text.")]
    [InlineData("qwen", "No XML or `<tool_call>` text in answers")]
    [InlineData("deepseek", "Be brief between tool calls")]
    [InlineData("openai", "Edit files only with `Edit` and `Write`, delete them only with `Delete`, and run commands only with `Bash`: this harness has no patch tool, no other shell tool and no plan-update tool.")]
    [InlineData("claude", "This harness is not Claude Code: it has no built-in to-do, notebook or web tools, sub-agents start only through `Agent`, and argument names are the ones in each tool's schema.")]
    [InlineData("claude", "Create no summary, notes or documentation files unless the task asks for them.")]
    [InlineData("claude", "Edit files only with `Edit` and `Write`, delete them only with `Delete`, and run commands only with `Bash`: this harness has no patch tool, no other shell tool and no plan-update tool.")]
    [InlineData("default", "Edit files only with `Edit` and `Write`, delete them only with `Delete`, and run commands only with `Bash`: this harness has no patch tool, no other shell tool and no plan-update tool.")]
    [InlineData("default", "Tool calls go in the tool-call field, never as XML or other text in your reasoning or answer.")]
    [InlineData("default", "Keep reasoning and answers in that language; never switch languages on your own.")]
    public void ShippedPromptVariants_CarryTheirModelSpecificRule(string variant, string rule)
    {
        Assert.Contains(rule, PromptVariants.GetVariant(variant));
    }
}
