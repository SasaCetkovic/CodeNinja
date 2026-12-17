using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     <c>PowerShell</c>: runs <c>pwsh -NoProfile -NonInteractive -Command &lt;command&gt;</c> (PowerShell 7.6 or later from
///     PATH) in the project root with <c>NO_COLOR=1</c>, and returns the combined output followed by
///     <c>exit code: &lt;n&gt;</c>. It shares <c>Bash</c>'s schema and output contract (<see cref="ShellProcess" />), with its
///     cap from <c>tools.powershell.timeout</c>. A <c>pwsh</c> that cannot start is one <c>error:</c> line.
/// </summary>
public sealed class PowerShellTool
{
    public const string Name = "PowerShell";
    private readonly int _capSeconds;
    private readonly string? _executable;

    private readonly string _projectRoot;

    /// <param name="executable">A test's stand-in program; <c>pwsh</c> from PATH (<see cref="ExecutablePaths" />) when null.</param>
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
        ShellProcess.TimeoutDescription(_capSeconds, PowerShellToolSettings.DefaultCallTimeoutMs) +
        "Prefer the Read, Grep, Glob, Write and Edit tools over Get-Content, Select-String, Get-ChildItem, Set-Content or Out-File for reading and changing files.";

    public ToolFunction Create()
    {
        return new ToolFunction(Name, Description, ShellProcess.Schema, ToolAccess.Exec, ExecuteAsync, managesOwnTimeout: true, truncation: ToolTruncation.HeadAndTail);
    }

    private async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        try
        {
            // A pwsh that is not on PATH throws as one that cannot start does.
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
