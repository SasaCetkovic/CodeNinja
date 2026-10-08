using System.ComponentModel;
using CodeNinja.Config;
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
    private readonly string _executable;

    private readonly string _projectRoot;

    /// <param name="executable">The program to run; <c>pwsh</c> from PATH unless a test supplies a stand-in.</param>
    public PowerShellTool(string projectRoot, int? capSeconds, string executable = "pwsh")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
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
        return new ToolFunction(Name, Description, ShellProcess.Schema, "exec", ExecuteAsync, managesOwnTimeout: true);
    }

    public async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        var startInfo = ShellProcess.StartInfo(_executable, _projectRoot);
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(ToolArgs.GetString(args, "command") ?? string.Empty);

        // Plain text: without it, redirected errors and tables carry ANSI escapes.
        startInfo.Environment["NO_COLOR"] = "1";
        try
        {
            return await ShellProcess.RunAsync(startInfo, args, _capSeconds, PowerShellToolSettings.DefaultCallTimeoutMs,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            var reason = string.Join(' ', ex.Message.Split(['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).TrimEnd('.');

            return $"error: cannot run pwsh: {reason}. PowerShell 7.6 or later must be on PATH";
        }
    }
}