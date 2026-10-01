using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace CodeNinja.Cli;

public record CheckResult(bool Success, string? ErrorMessage, int ExitCode);

public class EnvironmentChecker
{
    private readonly IProcessRunner _processRunner;
    private readonly Func<bool> _isWindows;
    private readonly Func<bool> _isMacOS;

    public EnvironmentChecker(
        IProcessRunner? processRunner = null,
        Func<bool>? isWindows = null,
        Func<bool>? isMacOS = null)
    {
        _processRunner = processRunner ?? new DefaultProcessRunner();
        _isWindows = isWindows ?? (() => RuntimeInformation.IsOSPlatform(OSPlatform.Windows));
        _isMacOS = isMacOS ?? (() => RuntimeInformation.IsOSPlatform(OSPlatform.OSX));
    }

    public CheckResult CheckEnvironment()
    {
        if (_isWindows())
        {
            return new CheckResult(
                false,
                "CodeNinja v1 supports Linux and macOS only. On Windows, please use WSL (Windows Subsystem for Linux).",
                2);
        }

        var gitCheck = CheckGit();
        if (!gitCheck.Success)
        {
            return gitCheck;
        }

        var bashCheck = CheckBash();
        if (!bashCheck.Success)
        {
            return bashCheck;
        }

        var rgCheck = CheckRipgrep();
        if (!rgCheck.Success)
        {
            return rgCheck;
        }

        return new CheckResult(true, null, 0);
    }

    public CheckResult CheckGit()
    {
        var result = _processRunner.Run("git", "--version");
        if (result.ExitCode != 0)
        {
            return new CheckResult(
                false,
                $"Missing prerequisite: git.\n{GetInstallHint("git")}",
                2);
        }

        return new CheckResult(true, null, 0);
    }

    public CheckResult CheckBash()
    {
        var result = _processRunner.Run("bash", "--version");
        if (result.ExitCode != 0)
        {
            return new CheckResult(
                false,
                $"Missing prerequisite: bash.\n{GetInstallHint("bash")}",
                2);
        }

        return new CheckResult(true, null, 0);
    }

    public CheckResult CheckRipgrep()
    {
        var result = _processRunner.Run("rg", "--version");
        if (result.ExitCode != 0)
        {
            return new CheckResult(
                false,
                $"Missing prerequisite: rg (ripgrep >= 15 is required).\n{GetInstallHint("rg")}",
                2);
        }

        var match = Regex.Match(result.StandardOutput, @"^\s*(?:ripgrep\s+)?(?<major>\d+)\.(?<minor>\d+)(?:\.(?<patch>\d+))?");
        if (!match.Success || !int.TryParse(match.Groups["major"].Value, out int majorVersion))
        {
            return new CheckResult(
                false,
                $"Missing prerequisite: rg version could not be parsed from '{result.StandardOutput.Trim()}'.\n{GetInstallHint("rg")}",
                2);
        }

        if (majorVersion < 15)
        {
            string foundVersion = match.Value;
            return new CheckResult(
                false,
                $"ripgrep version is older than required 15 (found: {foundVersion}).\n{GetUpgradeHint("rg")}",
                2);
        }

        return new CheckResult(true, null, 0);
    }

    private string GetInstallHint(string tool)
    {
        if (_isMacOS())
        {
            return tool switch
            {
                "rg" => "Install hint: brew install ripgrep",
                "git" => "Install hint: brew install git",
                "bash" => "Install hint: brew install bash",
                _ => $"Install hint: brew install {tool}"
            };
        }

        return tool switch
        {
            "rg" => "Install hint: on Ubuntu/Debian: sudo apt install ripgrep | on Fedora: sudo dnf install ripgrep | on Arch: sudo pacman -S ripgrep",
            "git" => "Install hint: on Ubuntu/Debian: sudo apt install git | on Fedora: sudo dnf install git | on Arch: sudo pacman -S git",
            "bash" => "Install hint: on Ubuntu/Debian: sudo apt install bash | on Fedora: sudo dnf install bash | on Arch: sudo pacman -S bash",
            _ => $"Install hint: please install {tool} using your distribution package manager"
        };
    }

    private string GetUpgradeHint(string tool)
    {
        if (_isMacOS())
        {
            return tool switch
            {
                "rg" => "Install hint: brew upgrade ripgrep",
                _ => $"Install hint: brew upgrade {tool}"
            };
        }

        return tool switch
        {
            "rg" => "Install hint: please upgrade ripgrep (>= 15) via your package manager or download binaries from https://github.com/BurntSushi/ripgrep/releases",
            _ => $"Install hint: please upgrade {tool} using your package manager"
        };
    }
}
