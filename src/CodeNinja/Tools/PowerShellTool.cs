using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

public sealed class PowerShellTool
{
    public const string Name = "PowerShell";
    private readonly int _capSeconds;
    private readonly string? _executable;

    private readonly string _projectRoot;

    public PowerShellTool(string projectRoot, int? capSeconds, string? executable = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        if (executable is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        }

        _projectRoot = projectRoot;
        _capSeconds = capSeconds is > 0 ? capSeconds.Value : PowerShellToolSettings.DefaultTimeoutSeconds;
        _executable = executable;
    }

    private string Description =>
        "Executes a given PowerShell command with `pwsh -NoProfile -NonInteractive -Command` and returns its combined output and errors, followed by a final line `exit code: <n>`. " +
        "The working directory is the project root; each call runs in a fresh PowerShell process, so state such as `Set-Location` or variables does not persist. " +
        "Stdin is closed, so interactive commands will not wait for input. " +
        "Without an explicit `exit`, the exit code is 0 when the last command succeeded and 1 when it failed. " +
        "In edit mode, append `; exit $LASTEXITCODE` when you need a native program's exact exit code. " +
        ShellProcess.TimeoutDescription(_capSeconds, PowerShellToolSettings.DefaultCallTimeoutMs);

    public ToolFunction Create(bool fileHints = true)
    {
        var description = fileHints ? Description +
            "Prefer the Read, Grep, Glob, Write and Edit tools over Get-Content, Select-String, Get-ChildItem, Set-Content or Out-File for reading and changing files."
            : Description.TrimEnd();
        return new ToolFunction(Name, description, ShellProcess.Schema, ToolAccess.Exec, ExecuteAsync, managesOwnTimeout: true, truncation: ToolTruncation.HeadAndTail);
    }

    private async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        try
        {
            var startInfo = ShellProcess.StartInfo(_executable ?? ExecutablePaths.Require(ExecutablePaths.Pwsh), _projectRoot);
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(ToolArgs.GetString(args, "command") ?? string.Empty);

            // Plain text: without it, redirected errors and tables carry ANSI escapes.
            startInfo.Environment["NO_COLOR"] = "1";

            return await ShellProcess.RunAsync(startInfo, args, _capSeconds, PowerShellToolSettings.DefaultCallTimeoutMs, cancellationToken);
        }
        catch (Win32Exception ex)
        {
            var reason = DisplayText.OneLine(ex.Message).TrimEnd('.');

            return $"error: cannot run pwsh: {reason}. PowerShell 7.6 or later must be on PATH";
        }
    }
}
