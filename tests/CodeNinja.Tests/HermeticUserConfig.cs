using System.Runtime.CompilerServices;
using CodeNinja.Config;

namespace CodeNinja.Tests;

/// <summary>
/// Even tests outside the CLI harness get a private profile. Tests in SequentialCli can nest a
/// fixture-specific profile (including across awaits); the caller owns and deletes that root.
/// </summary>
internal sealed class HermeticUserConfig : IDisposable
{
    internal static string HostRoot { get; } = Directory.CreateTempSubdirectory("cn-host-").FullName;
    private static volatile string _currentHome = Path.Combine(HostRoot, "home");
    private readonly string _previousHome = _currentHome;
    private readonly Dictionary<string, string?> _original = new();

    // A plain-directory fixture must not inherit the enclosing checkout's settings or hooks
    // when ProgramHarness opts in to project trust. Match ProjectRootResolver's physical walk.
    internal static void RequireStandaloneTemp(string path)
    {
        for (var dir = new DirectoryInfo(ProjectTrust.Canonical(path)); dir is not null; dir = dir.Parent)
        {
            if (Path.Exists(Path.Combine(dir.FullName, ".git")))
                throw new InvalidOperationException("Set TEMP/TMP or TMPDIR outside any Git checkout before running tests.");
        }
    }

    [ModuleInitializer]
    internal static void IsolateTestHost()
    {
        RequireStandaloneTemp(Path.GetTempPath());
        // On Windows neither HOME nor USERPROFILE redirects SpecialFolder.UserProfile. Inject the
        // actual path, not a second environment lookup, and keep it installed for the test host's life.
        UserProfile.GetHome = static () => _currentHome;
        Apply(_currentHome, Path.Combine(HostRoot, "config"), Path.Combine(HostRoot, "state"), Environment.SetEnvironmentVariable);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", HostRoot);
        Environment.SetEnvironmentVariable("XDG_CACHE_HOME", Path.Combine(HostRoot, "cache"));
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Combine(HostRoot, "data"));
        Environment.SetEnvironmentVariable("DOTNET_CLI_HOME", _currentHome);
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", Path.Combine(HostRoot, "gitconfig"));
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
        Environment.SetEnvironmentVariable("GIT_TERMINAL_PROMPT", "0");
        Environment.SetEnvironmentVariable("PYTHONNOUSERSITE", "1");
        // In-process loopback fixtures (including MCP) must not use a system proxy.
        HttpClient.DefaultProxy = new System.Net.WebProxy();

        // Don't auto-trust an inherited project, run shell startup files, or redirect fixture
        // Git commands into another working tree. Individual tests can still install their fakes.
        string[] inherited =
        [
            "CODENINJA_PROJECT_ROOT", "EDITOR", "VISUAL", "BASH_ENV", "ENV", "RIPGREP_CONFIG_PATH",
            "PYTHONHOME", "PYTHONPATH", "NODE_OPTIONS", "NODE_PATH", "GIT_DIR", "GIT_COMMON_DIR",
            "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES",
            "GIT_TEMPLATE_DIR", "GIT_CONFIG", "GIT_CONFIG_COUNT", "GIT_CONFIG_PARAMETERS", "GIT_EXEC_PATH",
            "GIT_EXTERNAL_DIFF", "GIT_ASKPASS", "SSH_ASKPASS", "SSH_AUTH_SOCK", "GIT_TRACE", "GIT_TRACE2",
            "GIT_TRACE2_EVENT", "GIT_TRACE2_PERF", "GIT_TRACE_SETUP", "GIT_TRACE_PERFORMANCE", "GIT_TRACE_PACKET",
            "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"
        ];
        foreach (var name in inherited) Environment.SetEnvironmentVariable(name, null);

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(HostRoot, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }

    public HermeticUserConfig(string root, string? stateHome = null)
    {
        Home = Path.Combine(root, "home");
        ConfigHome = Path.Combine(root, "config");
        StateHome = stateHome ?? Path.Combine(root, "state");
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(StateHome))
            throw new ArgumentException("Fixture user and state roots must be absolute.");

        try
        {
            Apply(Home, ConfigHome, StateHome, (name, value) =>
            {
                _original.Add(name, Environment.GetEnvironmentVariable(name));
                Environment.SetEnvironmentVariable(name, value);
            });
            _currentHome = Home;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Home { get; }
    public string ConfigHome { get; }
    public string StateHome { get; }
    public string UserSettingsPath => Path.Combine(ConfigHome, "codeninja", "settings.json");
    public string CodexHome => Path.Combine(Home, ".codex");

    private static void Apply(string home, string config, string state, Action<string, string?> set)
    {
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(config);
        // Don't pre-create state or .codex. Tests also cover missing and unwritable stores.
        set("HOME", home);
        set("XDG_CONFIG_HOME", config);
        set("XDG_STATE_HOME", state);
        set("CODEX_HOME", Path.Combine(home, ".codex"));
        set("CLAUDE_CONFIG_DIR", Path.Combine(home, ".claude"));
        if (OperatingSystem.IsWindows())
        {
            var drive = Path.GetPathRoot(home)!.TrimEnd('\\');
            set("USERPROFILE", home);
            set("HOMEDRIVE", drive);
            set("HOMEPATH", home[drive.Length..]);
            set("APPDATA", Path.Combine(home, "AppData", "Roaming"));
            set("LOCALAPPDATA", Path.Combine(home, "AppData", "Local"));
        }
        set("TMUX", null);
        set("TMUX_PANE", null);
        foreach (var name in HerdrSettings.PaneVariables) set(name, null);
    }

    public void Dispose()
    {
        _currentHome = _previousHome;
        foreach (var (name, value) in _original) Environment.SetEnvironmentVariable(name, value);
    }
}
