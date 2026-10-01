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
            Assert.Contains("Strict Tool Rules", systemMessage.Text);
            Assert.Contains("language: Respond in English", systemMessage.Text);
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
            int variantIdx = text.IndexOf("Strict Tool Rules");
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

    [Theory]
    [InlineData("glm")]
    [InlineData("deepseek")]
    [InlineData("kimi")]
    [InlineData("qwen")]
    public void ShippedPromptVariants_AreShort_StateStrictToolRules_AndResponseLanguageDirective(string variant)
    {
        string text = PromptVariants.GetVariant(variant);

        Assert.False(string.IsNullOrWhiteSpace(text));
        // Verify short length (< 1000 characters)
        Assert.True(text.Length < 1000, $"Prompt variant '{variant}' should be short (< 1000 chars), but was {text.Length}");
        Assert.Contains("Strict Tool Rules", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("language", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("English", text, StringComparison.OrdinalIgnoreCase);
    }
}
