using System.Collections.Frozen;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

// Snapshot the allowlist, not the mutable settings array. A null set leaves the existing
// registry (including its restricted startup policy) and legacy prompt entirely untouched.
internal sealed record HarnessPolicy(string Preset, int MapTokens, IReadOnlySet<string>? ToolNames, bool VerifyEnabled = false)
{
    public bool Includes(string name) => name == VerifyToolSettings.ToolName ? VerifyEnabled : ToolNames?.Contains(name) ?? true;

    public string? ModeError(AgentMode mode) => mode == AgentMode.Plan && !Includes(WriteTool.Name)
        ? $"The {Preset} harness cannot use plan mode without Write. Choose ask or edit, or include Write in harness.tools."
        : null;

    public static HarnessPolicy Resolve(Settings settings, AgentMode mode)
    {
        var config = settings.Harness ?? new HarnessSettings();
        config.ValidateEffective("effective settings", settings.Tools);
        var preset = config.Preset ?? "standard";
        var shell = BuiltInTools.ShellToolName(settings.Tools);
        var budget = config.RepoMapTokens ?? settings.CodeIntel?.RepoMapTokens ?? 4096;
        if (preset == "minimal")
        {
            if (settings.Restricted || !ExecutionIsolation.IsIsolated)
            {
                throw Invalid("minimal requires verified Docker isolation and project trust. Use isolated --trust-project --harness minimal; no local fallback.");
            }
            if (shell != BashTool.Name)
            {
                throw Invalid("The Docker worker provides Bash only. Set tools.shell to bash for minimal.");
            }
            budget = 0;
        }
        else if (preset == "lean")
        {
            budget = Math.Min(512, budget);
        }

        IEnumerable<string>? requested = preset switch
        {
            "lean" => [shell, ReadTool.Name, GrepTool.Name, EditTool.Name, WriteTool.Name],
            "minimal" => [shell],
            "custom" => config.Tools!,
            _ => null
        };
        var verifyEnabled = !settings.Restricted && settings.Tools?.Verify?.Mode is (VerifyToolSettings.Live or VerifyToolSettings.Snapshot) &&
            (preset == "standard" || (preset == "custom" && config.Tools!.Contains(VerifyToolSettings.ToolName, StringComparer.Ordinal)));
        if (!verifyEnabled)
        {
            requested = requested?.Where(name => name != VerifyToolSettings.ToolName);
        }
        if (settings.Restricted)
        {
            requested = requested?.Where(name => name is ReadTool.Name or WriteTool.Name or EditTool.Name or DeleteTool.Name);
            budget = 0;
        }
        var policy = new HarnessPolicy(preset, budget, requested?.ToFrozenSet(StringComparer.Ordinal), verifyEnabled);
        if (policy.ToolNames is { Count: 0 })
        {
            throw Invalid("No selected tools are available in restricted startup. Select Read, Edit, Write or Delete.");
        }
        if (policy.ModeError(mode) is { } problem)
        {
            throw Invalid(problem);
        }
        return policy;
    }

    private static SettingsValidationException Invalid(string reason) => new("effective settings", "harness", reason);
}

public partial class Repl
{
    private readonly HarnessPolicy _harness;

    private IReadOnlyList<AITool> HarnessTools(IEnumerable<AITool> tools) =>
        PromptAssembler.BuildToolsParameter(tools.Where(tool => _harness.Includes(tool.Name)));

    private string ModeBlock(AgentMode mode) => mode switch
    {
        _ when _harness.ToolNames is null && (!_settings.Restricted || Prompts.PromptVariants.Normalize(CurrentProfile.PromptVariant) != "descriptive") => mode.ContextBlock(_shellTool),
        AgentMode.Ask => "<cn-context kind=\"mode\">ask: read-only. Only read-only operations are permitted.</cn-context>",
        AgentMode.Edit => "<cn-context kind=\"mode\">edit: use only the available tools within the permitted scope.</cn-context>",
        _ => mode.ContextBlock(_shellTool)
    };

    private bool ChatToolHints => _harness.Includes(ChatTools.PostName) && _harness.Includes(ChatTools.ReadName);

    private string HarnessWakePrompt => _harness.Includes(ChatTools.PostName) ? WakePrompt :
        "You were mentioned in the session chat. Consider these messages within your task and permissions.";

    private void ShowHarness()
    {
        if (_harness.ToolNames is not null || _settings.Harness?.RepoMapTokens is not null)
        {
            _terminal.WriteLine($"Harness: {_harness.Preset} | repo map budget: {_harness.MapTokens} tokens | schemas: {Tools.Count}");
        }
    }
}
