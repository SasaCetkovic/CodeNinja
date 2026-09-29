using CodeNinja.Config;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
/// The built-in tool set for a session.
/// </summary>
public static class BuiltInTools
{
    public static IReadOnlyList<AITool> Create(string projectRoot, Settings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(settings);

        bool respectIgnore = settings.Search?.RespectIgnore ?? false;
        return
        [
            ReadTool.Create(),
            new GrepTool(projectRoot, respectIgnore).Create(),
            new GlobTool(projectRoot, respectIgnore).Create()
        ];
    }
}
