using System.Text.RegularExpressions;

namespace CodeNinja.Cli;

public record CheckResult(bool Success, string? ErrorMessage, int ExitCode);

/// <summary>
///     The startup check of the runtime prerequisites (AD-17): <c>git</c>, <c>bash</c> and <c>rg</c> 15 or later, on every
///     OS. A missing or too old one fails with exit code 2 and an install hint for the OS: <c>winget</c> on Windows,
///     Homebrew on macOS and the common package managers elsewhere.
/// </summary>
public partial class EnvironmentChecker
{
    private readonly Func<bool> _isMacOs;
    private readonly Func<bool> _isWindows;
    private readonly IProcessRunner _processRunner;

    /// <param name="processRunner">Runs the <c>--version</c> probes.</param>
    /// <param name="isWindows">Whether the hints are for Windows; <see cref="OperatingSystem.IsWindows" /> when null.</param>
    /// <param name="isMacOs">Whether the hints are for macOS; <see cref="OperatingSystem.IsMacOS" /> when null.</param>
    public EnvironmentChecker(
        IProcessRunner processRunner,
        Func<bool>? isWindows = null,
        Func<bool>? isMacOs = null)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _isWindows = isWindows ?? OperatingSystem.IsWindows;
        _isMacOs = isMacOs ?? OperatingSystem.IsMacOS;
    }

    /// <summary>Checks git, then bash, then rg; the first that fails is the result.</summary>
    public async Task<CheckResult> CheckEnvironmentAsync(CancellationToken cancellationToken)
    {
        var gitCheck = await CheckGitAsync(cancellationToken);

        if (!gitCheck.Success)
        {
            return gitCheck;
        }

        var bashCheck = await CheckBashAsync(cancellationToken);

        if (!bashCheck.Success)
        {
            return bashCheck;
        }

        var rgCheck = await CheckRipgrepAsync(cancellationToken);

        if (!rgCheck.Success)
        {
            return rgCheck;
        }

        return new CheckResult(true, null, 0);
    }

    private async Task<CheckResult> CheckGitAsync(CancellationToken cancellationToken)
    {
        var result = await _processRunner.RunAsync("git", "--version", null, cancellationToken);

        if (result.ExitCode != 0)
        {
            return new CheckResult(
                false,
                $"Missing prerequisite: git.\n{GetInstallHint("git")}",
                2);
        }

        return new CheckResult(true, null, 0);
    }

    private async Task<CheckResult> CheckBashAsync(CancellationToken cancellationToken)
    {
        var result = await _processRunner.RunAsync("bash", "--version", null, cancellationToken);

        if (result.ExitCode != 0)
        {
            return new CheckResult(
                false,
                $"Missing prerequisite: bash.\n{GetInstallHint("bash")}",
                2);
        }

        return new CheckResult(true, null, 0);
    }

    private async Task<CheckResult> CheckRipgrepAsync(CancellationToken cancellationToken)
    {
        var result = await _processRunner.RunAsync("rg", "--version", null, cancellationToken);

        if (result.ExitCode != 0)
        {
            return new CheckResult(
                false,
                $"Missing prerequisite: rg (ripgrep >= 15 is required).\n{GetInstallHint("rg")}",
                2);
        }

        var match = RipgrepVersion().Match(result.StandardOutput);

        if (!match.Success || !int.TryParse(match.Groups["major"].Value, out var majorVersion))
        {
            return new CheckResult(
                false,
                $"Missing prerequisite: rg version could not be parsed from '{result.StandardOutput.Trim()}'.\n{GetInstallHint("rg")}",
                2);
        }

        if (majorVersion < 15)
        {
            var foundVersion = match.Value;

            return new CheckResult(
                false,
                $"ripgrep version is older than required 15 (found: {foundVersion}).\n{GetUpgradeHint("rg")}",
                2);
        }

        return new CheckResult(true, null, 0);
    }

    private string GetInstallHint(string tool)
    {
        if (_isWindows())
        {
            return tool switch
            {
                "rg" => "Install hint: winget install BurntSushi.ripgrep.MSVC",
                "git" => "Install hint: winget install Git.Git",
                "bash" => "Install hint: bash comes with Git for Windows (winget install Git.Git); add its bin folder (for example C:\\Program Files\\Git\\bin) to PATH",
                _ => $"Install hint: winget install {tool}"
            };
        }

        if (_isMacOs())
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
        if (_isWindows())
        {
            return tool switch
            {
                "rg" => "Install hint: winget upgrade BurntSushi.ripgrep.MSVC",
                _ => $"Install hint: winget upgrade {tool}"
            };
        }

        if (_isMacOs())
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

    [GeneratedRegex(@"^\s*(?:ripgrep\s+)?(?<major>\d+)\.(?<minor>\d+)(?:\.(?<patch>\d+))?")]
    private static partial Regex RipgrepVersion();
}
