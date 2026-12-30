using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

public sealed class ZshTool
{
    public const string Name = "Zsh";
    private readonly int _capSeconds;
    private readonly string _projectRoot;

    public ZshTool(string projectRoot, int? capSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = projectRoot;
        _capSeconds = capSeconds is > 0 ? capSeconds.Value : ZshToolSettings.DefaultTimeoutSeconds;
    }

    public ToolFunction Create(bool fileHints = true)
    {
        var description = "Runs `zsh -f -o PIPE_FAIL -c` in a fresh shell at the project root without user startup files. Stdin is closed. " +
            "Returns combined stdout and stderr, then `exit code: <n>`. A pipeline reports its rightmost failure. " +
            "Use native zsh syntax: unmatched globs fail. Quote patterns meant for other commands, e.g. `git diff -- '*.cs'`. " +
            ShellProcess.TimeoutDescription(_capSeconds, ZshToolSettings.DefaultCallTimeoutMs);
        if (fileHints)
        {
            description += "Prefer the Read, Grep, Glob, Write and Edit tools over cat, grep, find, sed or echo redirection for reading and changing files.";
        }

        return new ToolFunction(Name, description.TrimEnd(), ShellProcess.Schema, ToolAccess.Exec, ExecuteAsync, managesOwnTimeout: true, truncation: ToolTruncation.HeadAndTail);
    }

    private async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        try
        {
            var startInfo = ShellProcess.StartInfo(ExecutablePaths.Require(ExecutablePaths.Zsh), _projectRoot);
            startInfo.ArgumentList.Add("-f");
            startInfo.ArgumentList.Add("-o");
            startInfo.ArgumentList.Add("PIPE_FAIL");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(ToolArgs.GetString(args, "command") ?? string.Empty);

            return await ShellProcess.RunAsync(startInfo, args, _capSeconds, ZshToolSettings.DefaultCallTimeoutMs, cancellationToken);
        }
        catch (Win32Exception ex)
        {
            var reason = DisplayText.OneLine(ex.Message).TrimEnd('.');
            return $"error: cannot run zsh: {reason}. Install zsh on PATH or change tools.shell";
        }
    }
}
