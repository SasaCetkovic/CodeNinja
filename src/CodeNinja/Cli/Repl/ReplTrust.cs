using CodeNinja.Agents;
using CodeNinja.CodeIntel;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    private void ShowSecurityStatus()
    {
        var trust = _settings.Restricted ? "restricted" : "trusted";
        _terminal.WriteLine($"Project trust: {trust} | Mode: {Mode.ToWire()} | Isolation: {ExecutionIsolation.Status}");
    }

    // Explicit allowlist: registering a new built-in or integration must never silently expose it here.
    private IReadOnlyList<AITool> RestrictedTools() => HarnessTools(
    [
        ReadTool.Create(_toolSettings.Read?.EffectiveMaxFullChars ?? ReadToolSettings.DefaultMaxFullChars, grepHint: false),
        WriteTool.Create(_harness.Includes(EditTool.Name)),
        EditTool.Create(),
        DeleteTool.Create()
    ]);

    private PrefixParts SessionPrefix(Profile profile, RepoMapSnapshot snapshot, SkillCatalog skills, IReadOnlyList<AITool>? tools = null)
    {
        var available = tools ?? Tools;
        var discovery = available.Any(t => t.Name == McpTools.DiscoverName);
        var verify = _harness.VerifyEnabled && available.Any(t => t.Name == VerifyToolSettings.ToolName);
        var parts = PromptAssembler.BuildPrefixParts(_projectRoot, profile, _userHomeOverride, snapshot, skills.Text,
            prompts: _prompts, shellTool: _shellTool, restricted: _settings.Restricted, toolNames: _harness.ToolNames,
            mcpDiscovery: discovery, verify: verify, systemPromptOverride: _systemPromptOverride);
        return !discovery && _settings.Mcp?.Exposure == McpSettings.Discovery ? PromptAssembler.WithoutMcpHint(parts) : parts;
    }

    private DeferredParts RestrictedParts(Profile profile, IReadOnlyList<AITool> tools)
    {
        var prefix = SessionPrefix(profile, RepoMapSnapshot.Empty, SkillCatalog.Empty);
        return new DeferredParts(RepoMapSnapshot.Empty, null, SkillCatalog.Empty, [], AgentTypeCatalog.Default, [], tools,
            prefix, PromptAssembler.BuildStablePrefix(prefix), PrefixHashes.Compute(tools, prefix), null);
    }
}
