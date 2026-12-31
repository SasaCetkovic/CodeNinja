using System.Diagnostics;

namespace CodeNinja.Cli;

internal sealed partial class VerifyCommands
{
    private static readonly string[] _developmentPaths =
    [
        "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CACHE_HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME",
        "CARGO_HOME", "RUSTUP_HOME", "GOROOT", "GOCACHE", "GOMODCACHE", "GOENV",
        "JAVA_HOME", "JDK_HOME", "GRADLE_USER_HOME", "M2_HOME", "MAVEN_USER_HOME",
        "NPM_CONFIG_CACHE", "PNPM_HOME", "NVM_DIR", "VOLTA_HOME", "COREPACK_HOME", "YARN_CACHE_FOLDER",
        "PIP_CACHE_DIR", "PYTHONUSERBASE", "UV_CACHE_DIR", "PYENV_ROOT", "CONDA_PREFIX", "GEM_HOME",
        "SDKROOT", "DEVELOPER_DIR", "CCACHE_DIR"
    ];
    private static readonly string[] _developmentValues =
    ["LANG", "LC_ALL", "LC_CTYPE", "LC_MESSAGES", "TZ", "RUSTUP_TOOLCHAIN", "GOOS", "GOARCH", "CGO_ENABLED", "MACOSX_DEPLOYMENT_TARGET"];

    private sealed record InstalledTool(string Root, string Bin, bool Python);
    private sealed record CommandEnvironment(SortedDictionary<string, string> Variables, InstalledTool[] Tools);
    private sealed record Invocation(
        string LaunchPath,
        string PhysicalPath,
        TurnNode Node,
        string[] Argv,
        bool InMirror,
        InstalledTool? Tool);

    // This is a fixed allowlist, not a prefix filter or a sandbox. Tools with a real HOME can
    // still load their own configuration. Never pass raw provider credentials or loader flags.
    internal Func<string, string?> EnvironmentValue { get; init; } = Environment.GetEnvironmentVariable;
    private bool Development => recipe.Environment != VerifyRecipeSettings.Isolated;

    private CommandEnvironment CaptureEnvironment()
    {
        var tools = Development ? InstalledTools().ToArray() : [];
        var variables = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["PYTHONDONTWRITEBYTECODE"] = "1" };
        var path = PathFolders(SearchPath(), tools).ToList();
        if (OperatingSystem.IsWindows()) variables["SystemRoot"] = External(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (Development)
        {
            CaptureDevelopmentVariables(variables);
            CaptureInstalledEnvironment(variables, path, tools);
        }
        variables["PATH"] = string.Join(Path.PathSeparator, path.Distinct(ProjectPaths.Comparer));
        return new(variables, tools);
    }

    private void CaptureDevelopmentVariables(SortedDictionary<string, string> variables)
    {
        foreach (var name in _developmentPaths)
            if (EnvironmentPath(EnvironmentValue(name)) is { } value) variables[name] = value;
        foreach (var name in _developmentValues)
            if (EnvironmentValue(name) is { Length: > 0 and <= 256 } value && !value.Any(char.IsControl)) variables[name] = value;
        foreach (var name in new[] { "GOPATH", "GEM_PATH" })
            if (PathFolders(EnvironmentValue(name), [], requireExisting: false).ToArray() is { Length: > 0 } folders)
                variables[name] = string.Join(Path.PathSeparator, folders);
        if (OperatingSystem.IsWindows() && variables.TryGetValue("USERPROFILE", out var profile)) variables.TryAdd("HOME", profile);
    }

    private void CaptureInstalledEnvironment(SortedDictionary<string, string> variables, List<string> path, InstalledTool[] tools)
    {
        if (tools.FirstOrDefault(tool => !tool.Python) is { } node) path.Insert(0, node.Bin);
        var venv = EnvironmentValue("VIRTUAL_ENV");
        if (tools.FirstOrDefault(tool => tool.Python && PathEquals(tool.Root, venv)) is { } active)
        {
            variables["VIRTUAL_ENV"] = active.Root;
            path.Insert(0, active.Bin);
        }
        else if (EnvironmentPath(venv) is { } externalVenv) variables["VIRTUAL_ENV"] = externalVenv;

        var modules = PathFolders(EnvironmentValue("NODE_PATH"), [], requireExisting: false).ToList();
        if (LiveRoot is not null)
        {
            var installedModules = Path.Combine(LiveRoot, "node_modules");
            if (!installedModules.Contains(Path.PathSeparator) && IsUnlinkedDirectory(installedModules)) modules.Add(installedModules);
        }
        if (modules.Count > 0) variables["NODE_PATH"] = string.Join(Path.PathSeparator, modules.Distinct(ProjectPaths.Comparer));
    }

    private string? EnvironmentPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path)) return null;
        try { return External(path); }
        catch (Exception ex) when (InspectionFailure(ex)) { return null; }
    }

    private IEnumerable<string> PathFolders(string? path, InstalledTool[] tools, bool requireExisting = true)
    {
        foreach (var folder in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (folder.Any(char.IsControl) || !Path.IsPathFullyQualified(folder) || requireExisting && !Directory.Exists(folder)) continue;
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            var approved = tools.FirstOrDefault(tool => PathEquals(tool.Bin, normalized));
            var canonical = approved?.Bin ?? EnvironmentPath(normalized);
            if (canonical is not null && !canonical.Contains(Path.PathSeparator)) yield return canonical;
        }
    }

    private IEnumerable<InstalledTool> InstalledTools()
    {
        if (LiveRoot is null) yield break;
        foreach (var relative in new[] { ".venv", "venv", "node_modules" })
        {
            var python = relative != "node_modules";
            var location = Path.Combine(LiveRoot, relative);
            var bin = Path.Combine(location, python ? (OperatingSystem.IsWindows() ? "Scripts" : "bin") : ".bin");
            if (!bin.Contains(Path.PathSeparator) && IsUnlinkedDirectory(bin)) yield return new(location, bin, python);
        }
    }

    private bool IsUnlinkedDirectory(string path)
    {
        try { return Directory.Exists(path) && PathEquals(path, ProjectTrust.Canonical(path, root)); }
        catch (Exception ex) when (InspectionFailure(ex)) { return false; }
    }

    private string TempParent() => External(Path.TrimEndingDirectorySeparator(Path.GetTempPath()));

    private string External(string path)
    {
        // Check the whole link chain against both roots, not just its eventual destination.
        var canonical = ProjectTrust.Canonical(path, root);
        if (LiveRoot is not null && !PathEquals(canonical, ProjectTrust.Canonical(path, LiveRoot)))
            throw new IOException("expected a stable path outside the checkout and snapshot");
        return canonical;
    }

    private static bool PathEquals(string path, string? other) => string.Equals(path, other, ProjectPaths.Comparison);

    private Invocation ResolveCommand(IReadOnlyList<string> argv, CommandEnvironment environment)
    {
        if (argv.Count == 0 || !VerifyRecipeSettings.IsExecutableName(argv[0])) throw new IOException("expected a portable executable name or project-relative path");
        var name = argv[0].StartsWith("./", StringComparison.Ordinal) ? argv[0][2..] : argv[0];
        var relative = argv[0].Contains('/');
        // Never ask Windows to launch a .cmd/.bat shim via a shell.
        var extensions = OperatingSystem.IsWindows() ? new[] { ".exe" } : [];
        string? executable;
        var mirror = false;
        InstalledTool? tool = null;
        if (relative)
        {
            var parts = name.Split('/');
            if (Development && LiveRoot is not null && parts is [var install, var bin, _] && IsInstalledBin(install, bin))
            {
                var directory = Path.Combine(LiveRoot, install, bin);
                tool = environment.Tools.FirstOrDefault(candidate => PathEquals(candidate.Bin, directory))
                    ?? throw new IOException("expected a local installed tool directory without links");
                executable = ExecutableSearch.FindInFolder(tool.Bin, parts[^1], extensions, CanLaunch);
                // An explicit venv also selects the interpreter for subprocesses, even if the
                // parent shell activated a different venv. Keep the resolved environment for hashing.
                if (tool.Python)
                {
                    var variables = environment.Variables;
                    variables["VIRTUAL_ENV"] = tool.Root;
                    var folders = variables["PATH"].Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
                    variables["PATH"] = string.Join(Path.PathSeparator, folders.Prepend(tool.Bin).Distinct(ProjectPaths.Comparer));
                }
            }
            else
            {
                var path = Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
                executable = ExecutableSearch.FindInFolder(Path.GetDirectoryName(path)!, Path.GetFileName(path), extensions, CanLaunch);
                mirror = true;
            }
        }
        else
        {
            executable = ExecutableSearch.FindOnPath(name, environment.Variables["PATH"], extensions, CanLaunch);
            if (executable is not null) tool = environment.Tools.FirstOrDefault(candidate => PathEquals(candidate.Bin, Path.GetDirectoryName(executable)));
        }
        if (executable is null) throw new IOException($"{argv[0]} was not found {(relative ? "at the configured tool path" : "on PATH")}");
        var physical = PhysicalExecutable(executable, mirror, tool);
        if (TurnNode.Inspect(physical, allowHardLinks: !mirror) is not { Regular: true, Size: > 0 } node || !OperatingSystem.IsWindows() && (node.Mode & 0x49) == 0)
            throw new IOException("unverifiable executable");
        // Invoke the alias, not its target: Python needs the venv name and rustup dispatches by argv[0].
        return new(executable, physical, node, argv.ToArray(), mirror, tool);

        static bool CanLaunch(string path) => !OperatingSystem.IsWindows() || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        static bool IsInstalledBin(string install, string bin) => install is ".venv" or "venv"
            ? bin == (OperatingSystem.IsWindows() ? "Scripts" : "bin") : install == "node_modules" && bin == ".bin";
    }

    private string PhysicalExecutable(string path, bool mirror, InstalledTool? tool)
    {
        if (tool is not null) return InstalledExecutable(path, tool);
        if (!mirror) return External(path);
        var canonical = ProjectTrust.Canonical(path, LiveRoot);
        if (!PathEquals(path, canonical) || ProjectPaths.TryRelative(root, canonical) is not { Length: > 0 })
            throw new IOException("project executable must be an unlinked file in the snapshot");
        return canonical;
    }

    private string InstalledExecutable(string path, InstalledTool tool)
    {
        if (!IsUnlinkedDirectory(tool.Bin)) throw new IOException("installed tool directory changed");
        var next = path;
        for (var links = 0; links < 40; links++)
        {
            var relative = ProjectPaths.TryRelative(tool.Root, next) ?? throw new IOException("installed tool link leaves its installation");
            var (target, suffix) = FirstInstalledLink(tool.Root, relative);
            if (target is null)
            {
                var physical = ProjectTrust.Canonical(next, root);
                if (PathEquals(next, physical)) return physical;
                throw new IOException("installed tool path changed while resolving links");
            }
            if (ProjectPaths.TryRelative(tool.Root, target) is null)
            {
                // venv installations commonly link their Python entry points to a separately
                // installed interpreter. No other link may escape the approved installation.
                if (!tool.Python || suffix.Length != 0 || !PythonName(path) || !PythonName(target))
                    throw new IOException("installed tool link leaves its installation");
                var physical = External(target);
                return PythonName(physical) ? physical : throw new IOException("expected an installed Python interpreter");
            }
            next = Path.Combine([target, .. suffix]);
        }
        throw new IOException("too many installed tool links");

        static bool PythonName(string candidate) => Path.GetFileName(candidate).StartsWith("python", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(candidate).StartsWith("pypy", StringComparison.OrdinalIgnoreCase);
    }

    private static (string? Target, string[] Suffix) FirstInstalledLink(string directory, string relative)
    {
        var parts = relative.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var component = Path.Combine(directory, parts[i]);
            if (File.GetAttributes(component).HasFlag(FileAttributes.ReparsePoint)) return (LinkTarget(component, directory), parts[(i + 1)..]);
            directory = component;
        }
        return (null, []);
    }

    private static string LinkTarget(string component, string parent)
    {
        FileSystemInfo entry = File.Exists(component) ? new FileInfo(component) : new DirectoryInfo(component);
        if (OperatingSystem.IsWindows()) return entry.ResolveLinkTarget(returnFinalTarget: false)?.FullName ?? throw new IOException("unsupported installed tool link");
        if (entry.LinkTarget is not { } target || target.Split('/').SkipWhile(part => part is "" or "." or "..").Contains(".."))
            throw new IOException("unsafe installed tool link");
        return Path.GetFullPath(target, parent);
    }

    private bool LaunchUnchanged(Invocation command) =>
        PathEquals(command.PhysicalPath, PhysicalExecutable(command.LaunchPath, command.InMirror, command.Tool)) &&
        TurnNode.Inspect(command.PhysicalPath, allowHardLinks: !command.InMirror) == command.Node;

    private ProcessStartInfo Command(Invocation command, CommandEnvironment environment, string scratch, string? report)
    {
        var start = new ProcessStartInfo(command.LaunchPath) { WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false };
        foreach (var arg in command.Argv.Skip(1)) start.ArgumentList.Add(arg == VerifyRecipeSettings.ReportArgument && report is not null ? report : arg);
        var env = start.Environment;
        env.Clear();
        foreach (var (name, value) in environment.Variables) env[name] = value;
        if (!env.ContainsKey("HOME")) env["HOME"] = scratch;
        env["TMPDIR"] = env["TEMP"] = env["TMP"] = scratch;
        if (OperatingSystem.IsWindows())
        {
            foreach (var name in new[] { "USERPROFILE", "APPDATA", "LOCALAPPDATA" })
                if (!env.ContainsKey(name)) env[name] = scratch;
        }
        return start;
    }
}
