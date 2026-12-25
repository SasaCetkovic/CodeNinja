namespace CodeNinja.Cli;

internal interface IExecutableResolver
{
    string? Resolve(string name);
}

internal sealed class PathExecutableResolver : IExecutableResolver
{
    public string? Resolve(string name)
    {
        return ExecutableSearch.FindOnPath(name);
    }
}
