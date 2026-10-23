using System.Text.RegularExpressions;

namespace CodeNinja.Cli;

public record CheckResult(bool Success, string? ErrorMessage, int ExitCode);

/// <summary>
///     The startup check of the runtime prerequisites: <c>git</c>, <c>bash</c> and <c>rg</c> 15 or later, on every
///     OS, each found in a folder of <c>PATH</c> (<see cref="ExecutablePaths" />) and probed there. A missing or too old
///     one fails with exit code 2 and an install hint for the OS: <c>winget</c> on Windows, Homebrew on macOS and the
///     common package managers elsewhere.
/// </summary>
public partial class EnvironmentChecker
{
    private readonly Func<string, string?> _findExecutable;
    private readonly Func<bool> _isMacOs;
    private readonly Func<bool> _isWindows;
    private readonly IProcessRunner _processRunner;

    /// <param name="processRunner">Runs the <c>--version</c> probes.</param>
    /// <param name="isWindows">Whether the hints are for Windows; <see cref="OperatingSystem.IsWindows" /> when null.</param>
    /// <param name="isMacOs">Whether the hints are for macOS; <see cref="OperatingSystem.IsMacOS" /> when null.</param>
    /// <param name="findExecutable">
    ///     The path a program is probed at, null when it is missing; <see cref="ExecutablePaths.Find" /> when null.
    /// </param>
    public EnvironmentChecker(
        IProcessRunner processRunner,
        Func<bool>? isWindows = null,
        Func<bool>? isMacOs = null,
        Func<string, string?>? findExecutable = null)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _isWindows = isWindows ?? OperatingSystem.IsWindows;
        _isMacOs = isMacOs ?? OperatingSystem.IsMacOS;
        _findExecutable = findExecutable ?? ExecutablePaths.Find;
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

        return Passed();
    }

    /// <summary>
    ///     <c>&lt;program&gt; --version</c> run at the path <see cref="_findExecutable" /> gives; null, with nothing
    ///     started, when it gives none.
    /// </summary>
    private async Task<ProcessResult?> ProbeAsync(string program, CancellationToken cancellationToken)
    {
        return _findExecutable(program) is { } path
            ? await _processRunner.RunAsync(path, "--version", null, cancellationToken)
            : null;
    }

    private async Task<CheckResult> CheckGitAsync(CancellationToken cancellationToken)
    {
        if (await ProbeAsync(ExecutablePaths.Git, cancellationToken) is not { ExitCode: 0 })
        {
            return Failed($"Missing prerequisite: git.\n{GetInstallHint("git")}");
        }

        return Passed();
    }

    private async Task<CheckResult> CheckBashAsync(CancellationToken cancellationToken)
    {
        if (await ProbeAsync(ExecutablePaths.Bash, cancellationToken) is not { ExitCode: 0 })
        {
            return Failed($"Missing prerequisite: bash.\n{GetInstallHint("bash")}");
        }

        return Passed();
    }

    private async Task<CheckResult> CheckRipgrepAsync(CancellationToken cancellationToken)
    {
        if (await ProbeAsync(ExecutablePaths.Ripgrep, cancellationToken) is not { ExitCode: 0 } result)
        {
            return Failed($"Missing prerequisite: rg (ripgrep >= 15 is required).\n{GetInstallHint("rg")}");
        }

        var match = RipgrepVersion().Match(result.StandardOutput);

        if (!match.Success || !int.TryParse(match.Groups["major"].Value, out var majorVersion))
        {
            return Failed($"Missing prerequisite: rg version could not be parsed from '{result.StandardOutput.Trim()}'.\n{GetInstallHint("rg")}");
        }

        if (majorVersion < 15)
        {
            var foundVersion = match.Value;

            return Failed($"ripgrep version is older than required 15 (found: {foundVersion}).\n{GetUpgradeHint("rg")}");
        }

        return Passed();
    }

    private static CheckResult Passed()
    {
        return new CheckResult(Success: true, ErrorMessage: null, ExitCode: 0);
    }

    /// <summary>A failed check: exit code 2, with <paramref name="message" /> as its error.</summary>
    private static CheckResult Failed(string message)
    {
        return new CheckResult(Success: false, message, ExitCode: 2);
    }

    private string GetInstallHint(string tool)
    {
        if (_isWindows())
        {
            return tool switch
            {
                "rg" => "Install hint: winget install BurntSushi.ripgrep.MSVC",
                "git" => "Install hint: winget install Git.Git",
                "bash" => "Install hint: winget install Git.Git. CodeNinja runs the bin\\bash.exe of the Git for Windows install whose git is on PATH (its cmd folder on PATH is enough), otherwise the first bash on PATH that is not WSL's",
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
