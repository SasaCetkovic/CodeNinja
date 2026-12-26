using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

public sealed class BashTool
{
    public const string Name = "Bash";
    private readonly int _capSeconds;

    private readonly string _projectRoot;

    public BashTool(string projectRoot, int? capSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = projectRoot;
        _capSeconds = capSeconds is > 0 ? capSeconds.Value : BashToolSettings.DefaultTimeoutSeconds;
    }

    private string Description =>
        "Executes a given bash command with `bash -c` and returns its combined stdout and stderr, followed by a final line `exit code: <n>`. " +
        "The working directory is the project root; each call runs in a fresh shell, so state such as `cd` or exported variables does not persist. " +
        "Stdin is closed, so interactive commands will not wait for input. " +
        ShellProcess.TimeoutDescription(_capSeconds, BashToolSettings.DefaultCallTimeoutMs);

    public ToolFunction Create(bool fileHints = true)
    {
        var description = fileHints ? Description +
            "Prefer the Read, Grep, Glob, Write and Edit tools over cat, grep, find, sed or echo redirection for reading and changing files."
            : Description.TrimEnd();
        return new ToolFunction(Name, description, ShellProcess.Schema, ToolAccess.Exec, ExecuteAsync, managesOwnTimeout: true, truncation: ToolTruncation.HeadAndTail);
    }

    private async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        var startInfo = ShellProcess.StartInfo(ExecutablePaths.Require(ExecutablePaths.Bash), _projectRoot);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(ToolArgs.GetString(args, "command") ?? string.Empty);

        return await ShellProcess.RunAsync(startInfo, args, _capSeconds, BashToolSettings.DefaultCallTimeoutMs, cancellationToken);
    }
}
