using System.Text;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

public static class WriteTool
{
    public const string Name = "Write";

    private const string _Description =
        "Writes a file to the local filesystem. This tool will overwrite the existing file if there is one at the provided path. " +
        "The file_path parameter must be an absolute path, not a relative path. Missing parent directories are created. " +
        "Syntax diagnostics for supported files are advisory and do not undo a successful write.";
    private const string _EditHint = " Prefer the Edit tool for changing existing files; use Write for new files or complete rewrites.";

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

    public static ToolFunction Create(bool editHint = true)
    {
        return ToolFunction.NativeFile(Name, editHint ? _Description + _EditHint : _Description, _Schema, ToolAccess.Write, ExecuteAsync, ["file_path"]);
    }

    private static async Task<string> ExecuteAsync(AIFunctionArguments args, NativeFileCall? call, CancellationToken cancellationToken)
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

        // Canceling mid-write could truncate the file. Run off-thread so Ctrl+C or a timeout can
        // release the caller without interrupting a write already in progress.
        await Task.Run(() =>
        {
            if (call == null)
            {
                File.WriteAllText(filePath, content, _utf8NoBom);
                return;
            }

            var bytes = _utf8NoBom.GetBytes(content);
            call.Attempted = true;
            File.WriteAllBytes(filePath, bytes);
            call.Written(bytes);
        }, cancellationToken);

        return existed
            ? $"The file {filePath} has been updated successfully."
            : $"File created successfully at: {filePath}";
    }
}
