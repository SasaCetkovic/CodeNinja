namespace CodeNinja.Exceptions;

/// <summary>
///     A prompt name that resolves in no tier (an invalid name is always unknown):
///     <c>
///         Unknown prompt variant '&lt;name&gt;': no &lt;name&gt;.md in &lt;project folder&gt; or &lt;user folder&gt;, and no shipped
///         prompt of that name (shipped: claude, deepseek, default, glm, kimi, openai, qwen)
///     </c>
///     . Only the known folders are listed.
/// </summary>
public sealed class UnknownPromptException : PromptException
{
    public UnknownPromptException(string name, string? projectDirectory, string? userDirectory)
        : base(BuildMessage(name, projectDirectory, userDirectory))
    {
        Name = name;
    }

    /// <summary>The normalized name.</summary>
    public string Name { get; }

    private static string BuildMessage(string name, string? projectDirectory, string? userDirectory)
    {
        var folders = new[] { projectDirectory, userDirectory }.OfType<string>().ToArray();
        var where = folders.Length == 0 ? string.Empty : $"no {name}.md in {string.Join(" or ", folders)}, and ";

        return $"Unknown prompt variant '{name}': {where}no shipped prompt of that name.";
    }
}
