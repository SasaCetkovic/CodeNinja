using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Lsp;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     The built-in tool set for a session.
/// </summary>
public static class BuiltInTools
{
    /// <param name="searchRanker">Ranks the <c>Search</c> shortlist; null keeps Grep order (the composition root supplies it).</param>
    /// <param name="symbolIndex">
    ///     The index Search and Symbols share; null creates one (the composition root may pass its own
    ///     to share it with further Search instances).
    /// </param>
    /// <param name="lspManager">
    ///     The session's language servers, which the <c>LSP</c> tool starts and the caller disposes; null creates one that
    ///     starts no server until the first <c>LSP</c> call (the composition root passes the one it disposes).
    /// </param>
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

        // One denylist (defaults plus search.sensitiveFiles) for Grep, Glob and Search.
        var sensitiveFiles = SensitiveFiles.FromSettings(projectRoot, settings);

        // One index so Search and Symbols share the stamp-keyed definition cache.
        symbolIndex ??= new SymbolIndex();

        return
        [
            ShellTool(projectRoot, settings.Tools),
            ReadTool.Create(),
            new GrepTool(projectRoot, respectIgnore, sensitiveFiles).Create(),
            new GlobTool(projectRoot, respectIgnore, sensitiveFiles).Create(),
            CreateSearch(projectRoot, settings, searchRanker, symbolIndex, sensitiveFiles),
            new SymbolsTool(projectRoot, symbolIndex).Create(),
            new LspTool(lspManager ?? new LspManager(projectRoot, settings.Lsp)).Create(),
            WriteTool.Create(),
            EditingTool(editFormat),
            DeleteTool.Create()
        ];
    }

    /// <summary>
    ///     The name of the session's one shell tool: <c>PowerShell</c> when <c>tools.shell</c> is <c>powershell</c>,
    ///     <c>Bash</c> when it is <c>bash</c>, and when it is unset, <c>PowerShell</c> on Windows and <c>Bash</c> elsewhere.
    /// </summary>
    public static string ShellToolName(ToolSettings? tools, bool isWindows)
    {
        return (tools?.Shell ?? Shells.PlatformDefault(isWindows)) == Shells.PowerShell ? PowerShellTool.Name : BashTool.Name;
    }

    /// <summary>
    ///     <see cref="ShellToolName(ToolSettings?, bool)" /> for this platform.
    /// </summary>
    public static string ShellToolName(ToolSettings? tools)
    {
        return ShellToolName(tools, OperatingSystem.IsWindows());
    }

    private static ToolFunction ShellTool(string projectRoot, ToolSettings? tools)
    {
        return ShellToolName(tools) == PowerShellTool.Name
            ? new PowerShellTool(projectRoot, tools?.PowerShell?.Timeout).Create()
            : new BashTool(projectRoot, tools?.Bash?.Timeout).Create();
    }

    /// <summary>
    ///     The session's <c>Search</c> tool; child sessions build theirs here too, so both stay configured alike. Without
    ///     <paramref name="sensitiveFiles" />, the denylist is built from <paramref name="projectRoot" /> and
    ///     <c>search.sensitiveFiles</c>.
    /// </summary>
    internal static ToolFunction CreateSearch(
        string projectRoot,
        Settings settings,
        ISearchRanker? ranker,
        SymbolIndex symbolIndex,
        SensitiveFiles? sensitiveFiles = null)
    {
        return new SearchTool(projectRoot, settings.Search?.RespectIgnore ?? false, ranker: ranker, symbolIndex: symbolIndex, sensitiveFiles: sensitiveFiles ?? SensitiveFiles.FromSettings(projectRoot, settings)).Create();
    }

    /// <summary>
    ///     Resolves a profile's <c>editFormat</c> to its editing tool: <c>searchReplace</c> (or unset) → <c>Edit</c>.
    /// </summary>
    private static ToolFunction EditingTool(string? editFormat)
    {
        return editFormat switch
        {
            null or EditFormats.SearchReplace => EditTool.Create(),
            _ => throw new ArgumentException($"Unsupported editFormat '{editFormat}'; must be '{EditFormats.SearchReplace}'", nameof(editFormat))
        };
    }
}
