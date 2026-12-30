using CodeNinja.CodeIntel;
using CodeNinja.Lsp;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

public static class BuiltInTools
{
    /// <param name="lspManager">Pass a session-owned manager so the caller can dispose the language servers.</param>
    public static IReadOnlyList<AITool> Create(
        string projectRoot,
        Settings settings,
        string? editFormat = null,
        ISearchRanker? searchRanker = null,
        SymbolIndex? symbolIndex = null,
        LspManager? lspManager = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(settings);

        var respectIgnore = settings.Search?.RespectIgnore ?? false;

        var sensitiveFiles = SensitiveFiles.FromSettings(projectRoot, settings);

        // One index so Search and Symbols share the stamp-keyed definition cache.
        symbolIndex ??= new SymbolIndex();

        return
        [
            ShellTool(projectRoot, settings.Tools, settings.Harness?.Preset is null or "standard"),
            ReadTool.Create(settings.Tools?.Read?.EffectiveMaxFullChars ?? ReadToolSettings.DefaultMaxFullChars, settings.Harness?.Tools?.Contains(GrepTool.Name) ?? true),
            new GrepTool(projectRoot, respectIgnore, sensitiveFiles).Create(),
            new GlobTool(projectRoot, respectIgnore, sensitiveFiles).Create(),
            CreateSearch(projectRoot, settings, searchRanker, symbolIndex, sensitiveFiles),
            new SymbolsTool(projectRoot, symbolIndex, sensitiveFiles).Create(),
            new LspTool(lspManager ?? new LspManager(projectRoot, settings.Lsp)).Create(),
            WriteTool.Create(settings.Harness?.Tools?.Contains(EditTool.Name) ?? true),
            EditingTool(editFormat),
            DeleteTool.Create()
        ];
    }

    public static string ShellToolName(ToolSettings? tools)
    {
        return Shells.ToolName(tools);
    }

    private static ToolFunction ShellTool(string projectRoot, ToolSettings? tools, bool fileHints)
    {
        return ShellToolName(tools) switch
        {
            PowerShellTool.Name => new PowerShellTool(projectRoot, tools?.PowerShell?.Timeout).Create(fileHints),
            ZshTool.Name => new ZshTool(projectRoot, tools?.Zsh?.Timeout).Create(fileHints),
            _ => new BashTool(projectRoot, tools?.Bash?.Timeout).Create(fileHints)
        };
    }

    // Child sessions use this factory to keep their Search configuration in sync with the parent's.
    internal static ToolFunction CreateSearch(
        string projectRoot,
        Settings settings,
        ISearchRanker? ranker,
        SymbolIndex symbolIndex,
        SensitiveFiles? sensitiveFiles = null)
    {
        return new SearchTool(projectRoot, settings.Search?.RespectIgnore ?? false, ranker: ranker, symbolIndex: symbolIndex, sensitiveFiles: sensitiveFiles ?? SensitiveFiles.FromSettings(projectRoot, settings)).Create();
    }

    private static ToolFunction EditingTool(string? editFormat)
    {
        return editFormat switch
        {
            null or EditFormats.SearchReplace => EditTool.Create(),
            _ => throw new ArgumentException($"Unsupported editFormat '{editFormat}'; must be '{EditFormats.SearchReplace}'", nameof(editFormat))
        };
    }
}
