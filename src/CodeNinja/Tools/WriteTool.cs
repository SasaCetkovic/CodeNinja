using System.Text;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     <c>Write</c>: creates or overwrites a file by absolute path (Claude Code shape), creating missing parent folders.
/// </summary>
public static class WriteTool
{
    public const string Name = "Write";

    private const string _Description =
        "Writes a file to the local filesystem. This tool will overwrite the existing file if there is one at the provided path. " +
        "The file_path parameter must be an absolute path, not a relative path. Missing parent directories are created. " +
        "Prefer the Edit tool for changing existing files; use Write for new files or complete rewrites.";

    private const string _Schema = """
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

    private static readonly UTF8Encoding _utf8NoBom = new(false);

    public static ToolFunction Create()
    {
        return new ToolFunction(Name, _Description, _Schema, ToolAccess.Write, ExecuteAsync, ["file_path"]);
    }

    /// <summary>
    ///     Writes the file. A cancellation before the write leaves everything as it was, missing parent folders included;
    ///     once the write starts it is never cut short by cancellation.
    /// </summary>
    private static async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        if (!ToolArgs.TryGetAbsoluteFilePath(args, out var filePath, out var error))
        {
            return error;
        }

        if (ToolArgs.DirectoryError(filePath) is { } failure)
        {
            return failure;
        }

        var content = ToolArgs.GetString(args, "content") ?? string.Empty;
        var existed = File.Exists(filePath);

        cancellationToken.ThrowIfCancellationRequested();
        var parent = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        // The token only decides whether the write starts: a cancel mid-write could leave the file truncated, so a
        // started write is never cut short by cancellation. It runs off the caller's thread, so the invoker's timeout and
        // a Ctrl+C still release the call while a slow write finishes.
        await Task.Run(() => File.WriteAllText(filePath, content, _utf8NoBom), cancellationToken);

        return existed
            ? $"The file {filePath} has been updated successfully."
            : $"File created successfully at: {filePath}";
    }
}
