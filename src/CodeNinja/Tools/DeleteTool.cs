using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     <c>Delete</c>: removes one file by absolute path. A symbolic link is removed itself, never its target; directories
///     are refused.
/// </summary>
public static class DeleteTool
{
    public const string Name = "Delete";

    private const string Description =
        "Deletes a file from the local filesystem. The file_path parameter must be an absolute path, not a relative path. " +
        "Only files can be deleted: a symbolic link is removed itself, not its target, and directories are refused.";

    private const string Schema = """
                                  {
                                    "type": "object",
                                    "properties": {
                                      "file_path": { "type": "string", "description": "The absolute path to the file to delete (must be absolute, not relative)" }
                                    },
                                    "required": ["file_path"],
                                    "additionalProperties": false
                                  }
                                  """;

    public static ToolFunction Create()
    {
        return new ToolFunction(Name, Description, Schema, "write", ExecuteAsync, ["file_path"]);
    }

    public static Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        var filePath = ToolArgs.GetString(args, "file_path") ?? string.Empty;

        if (!Path.IsPathFullyQualified(filePath)) return Task.FromResult("error: file_path must be an absolute path");

        // Not FileSystemInfo.Exists: that follows a symbolic link, and a dangling link must still be removable.
        var info = new FileInfo(filePath);
        var isLink = info.LinkTarget != null;

        if (!isLink && Directory.Exists(filePath)) return Task.FromResult($"error: {filePath} is a directory; Delete removes files only");

        if (!isLink && !info.Exists) return Task.FromResult($"error: {filePath} does not exist");

        if (isLink && info.Attributes.HasFlag(FileAttributes.Directory))

            // A link to a directory is a directory entry on Windows; Directory.Delete removes only the link.
            Directory.Delete(filePath);
        else
            File.Delete(filePath);

        return Task.FromResult($"Deleted {filePath}");
    }
}