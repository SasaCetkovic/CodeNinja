using System.Text;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     <c>Write</c>: creates or overwrites a file by absolute path (Claude Code shape), creating missing parent folders.
/// </summary>
public static class WriteTool
{
    public const string Name = "Write";

    private const string Description =
        "Writes a file to the local filesystem. This tool will overwrite the existing file if there is one at the provided path. " +
        "The file_path parameter must be an absolute path, not a relative path. Missing parent directories are created. " +
        "Prefer the Edit tool for changing existing files; use Write for new files or complete rewrites.";

    private const string Schema = """
                                  {
                                    "type": "object",
                                    "properties": {
                                      "file_path": { "type": "string", "description": "The absolute path to the file to write (must be absolute, not relative)" },
                                      "content": { "type": "string", "description": "The content to write to the file" }
                                    },
                                    "required": ["file_path", "content"],
                                    "additionalProperties": false
                                  }
                                  """;

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static ToolFunction Create()
    {
        return new ToolFunction(Name, Description, Schema, "write", ExecuteAsync, ["file_path"]);
    }

    public static async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        var filePath = ToolArgs.GetString(args, "file_path") ?? string.Empty;

        if (!Path.IsPathFullyQualified(filePath)) return "error: file_path must be an absolute path";

        if (Directory.Exists(filePath)) return $"error: {filePath} is a directory";

        var content = ToolArgs.GetString(args, "content") ?? string.Empty;
        var existed = File.Exists(filePath);

        var parent = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        // Not cancellable: a cancel mid-write could leave the file truncated.
        await File.WriteAllTextAsync(filePath, content, Utf8NoBom, CancellationToken.None).ConfigureAwait(false);

        return existed
            ? $"The file {filePath} has been updated successfully."
            : $"File created successfully at: {filePath}";
    }
}