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
    public void BuildStablePrefix_LoadsProjectAgentsAndClaudeAndUserClaude_InCorrectOrder()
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

            // Verify all present
            Assert.Contains("Project Agents Rules", text);
            Assert.Contains("Project Claude Guidelines", text);
            Assert.Contains("User Global Preferences", text);

            // Verify order: Variant -> AGENTS.md -> CLAUDE.md -> user CLAUDE.md
            int variantIdx = text.IndexOf("Strict tool rules");
            int agentsIdx = text.IndexOf("Project Agents Rules");
            int claudeIdx = text.IndexOf("Project Claude Guidelines");
            int userClaudeIdx = text.IndexOf("User Global Preferences");

            Assert.True(variantIdx >= 0, "Variant must be present");
            Assert.True(variantIdx < agentsIdx, "Variant must precede AGENTS.md");
            Assert.True(agentsIdx < claudeIdx, "AGENTS.md must precede project CLAUDE.md");
            Assert.True(claudeIdx < userClaudeIdx, "Project CLAUDE.md must precede user CLAUDE.md");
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
        ["Bash", "Read", "Grep", "Glob", "Search", "Symbols", "Write", "Edit", "Skill", "Agent"];

    public static TheoryData<string> Variants => new() { "glm", "deepseek", "kimi", "qwen" };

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

    [Fact]
    public void UnknownPromptVariant_Throws()
    {
        Assert.Throws<ArgumentException>(() => PromptVariants.GetVariant("no-such-variant-" + Guid.NewGuid().ToString("N")));
    }

    [Theory]
    [InlineData("glm", "Keep reasoning and answers in English unless the user writes in another language; never drift into Chinese on your own.")]
    [InlineData("kimi", "Tool calls go in the tool-call field, never inside reasoning or text.")]
    [InlineData("qwen", "No XML or `<tool_call>` text in answers")]
    [InlineData("deepseek", "Be brief between tool calls")]
    public void ShippedPromptVariants_CarryTheirModelSpecificRule(string variant, string rule)
    {
        Assert.Contains(rule, PromptVariants.GetVariant(variant));
    }
}
