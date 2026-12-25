namespace CodeNinja.Exceptions;

public sealed class UnknownPromptException : PromptException
{
    public UnknownPromptException(string name, string? projectDirectory, string? userDirectory)
        : base(BuildMessage(name, projectDirectory, userDirectory))
    {
        Name = name;
    }

    public string Name { get; }

    private static string BuildMessage(string name, string? projectDirectory, string? userDirectory)
    {
        var folders = new[] { projectDirectory, userDirectory }.OfType<string>().ToArray();
        var where = folders.Length == 0 ? string.Empty : $"no {name}.md in {string.Join(" or ", folders)}, and ";

        return $"Unknown prompt variant '{name}': {where}no shipped prompt of that name.";
    }
}
