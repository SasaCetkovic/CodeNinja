using CodeNinja.Config;

namespace CodeNinja.Cli;

/// <summary>Finds an external runner's binary, such as <c>claude</c> or <c>agy</c>.</summary>
internal interface IExecutableResolver
{
    /// <summary>The full path of the executable named <paramref name="name" />; null when there is none.</summary>
    string? Resolve(string name);
}

/// <summary>Looks the executable up in the folders of <c>PATH</c> (<see cref="ExecutableSearch.FindOnPath(string, bool)" />).</summary>
internal sealed class PathExecutableResolver : IExecutableResolver
{
    public string? Resolve(string name)
    {
        return ExecutableSearch.FindOnPath(name);
    }
}
