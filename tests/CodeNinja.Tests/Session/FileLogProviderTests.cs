using System.Diagnostics;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Mcp;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests.Session;

/// <summary>
/// The operator log, <see cref="FileLogProvider"/>, in the container's logger factory (<see cref="CodeNinjaLogging"/>):
/// nothing is written without <c>logging.file</c>; with it, one JSON object per entry at or above its category's level
/// (<c>logging.logLevel</c>, the longest prefix winning, ignoring case), with the session id of the innermost scope;
/// entries logged before the settings are applied are held and then written or dropped; the levels never filter the
/// session log; and IO failures never reach the caller.
/// </summary>
public sealed class FileLogProviderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-file-log-").FullName;
    private readonly ServiceProvider _services;

    public FileLogProviderTests()
    {
        _services = new ServiceCollection().AddLogging(builder => builder.AddCodeNinjaLogging()).BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private FileLogOptions Options => _services.GetRequiredService<FileLogOptions>();

    private ILogger<T> Logger<T>() => _services.GetRequiredService<ILogger<T>>();

    private string LogFile => Path.Combine(_root, "logs", "cn.log");

    private JsonElement[] FileLines() => File.Exists(LogFile)
        ? File.ReadAllLines(LogFile).Select(l => JsonDocument.Parse(l).RootElement).ToArray()
        : [];

    private void Configure(string? file, params (string Category, string Level)[] levels) =>
        Options.Configure(new LoggingSettings(levels.Length == 0 ? null : levels.ToDictionary(l => l.Category, l => l.Level), file));

    [Fact]
    public void WithoutALogFile_NothingIsWritten_AndHeldEntriesAreDropped()
    {
        Logger<FileLogProviderTests>().LogWarning("before the settings");
        Configure(null, ("default", "Trace"));
        Logger<FileLogProviderTests>().LogWarning("after the settings");

        Assert.False(Directory.Exists(Path.Combine(_root, "logs")));
    }

    [Fact]
    public void WithALogFile_EachEntryIsOneJsonLine_WithTheSessionOfTheInnermostScope()
    {
        Configure(LogFile, ("default", "Debug"));
        var logger = Logger<McpConnections>();
        using var context = SessionLogContext.Bound(Path.Combine(_root, "sessions"), "s1");

        using (logger.BeginScope(context))
        {
            logger.McpServerConnected("srv", 3);
            logger.LoopStopped("Bash", 3, 3, null);
        }

        logger.LogError(new InvalidOperationException("boom"), "outside {thing}", "x");

        var lines = FileLines();
        Assert.Equal(3, lines.Length);
        Assert.Equal(["ts", "level", "category", "eventId", "event", "session", "message", "fields", "exception"], lines[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal("Debug", lines[0].GetProperty("level").GetString());
        Assert.Equal("CodeNinja.Mcp.McpConnections", lines[0].GetProperty("category").GetString());
        Assert.Equal(401, lines[0].GetProperty("eventId").GetInt32());
        Assert.Equal("mcp-server-connected", lines[0].GetProperty("event").GetString());
        Assert.Equal("s1", lines[0].GetProperty("session").GetString());
        Assert.Equal("MCP server srv connected with 3 tools", lines[0].GetProperty("message").GetString());
        Assert.Equal("""{"server":"srv","toolCount":3}""", lines[0].GetProperty("fields").GetRawText());
        Assert.Equal(JsonValueKind.Null, lines[0].GetProperty("exception").ValueKind);

        Assert.Equal("loop", lines[1].GetProperty("event").GetString());
        Assert.Equal("Warning", lines[1].GetProperty("level").GetString());
        Assert.Equal(JsonValueKind.Null, lines[1].GetProperty("fields").GetProperty("profile").ValueKind);

        Assert.Equal(JsonValueKind.Null, lines[2].GetProperty("event").ValueKind);
        Assert.Equal(JsonValueKind.Null, lines[2].GetProperty("session").ValueKind);
        Assert.Equal("outside x", lines[2].GetProperty("message").GetString());
        Assert.Equal("x", lines[2].GetProperty("fields").GetProperty("thing").GetString());
        Assert.Contains("InvalidOperationException: boom", lines[2].GetProperty("exception").GetString());

        // The session log got the diagnostics kind only.
        var sessionLog = File.ReadAllLines(Path.Combine(_root, "sessions", "s1.log.jsonl"));
        Assert.Equal("loop", JsonDocument.Parse(Assert.Single(sessionLog)).RootElement.GetProperty("kind").GetString());
    }

    [Fact]
    public void ARecordEvent_HasItsFieldsExpanded_AndAMessageWithoutThem()
    {
        Configure(LogFile);

        Logger<McpConnections>().McpServerStderr(new McpStderrDiagnostic("srv"));

        var line = Assert.Single(FileLines());
        Assert.Equal("""{"server":"srv","reason":"server-stderr"}""", line.GetProperty("fields").GetRawText());
        Assert.Equal("MCP server wrote to stderr", line.GetProperty("message").GetString());
    }

    [Fact]
    public void TheDefaultLevel_IsInformation()
    {
        Configure(LogFile);
        var logger = Logger<ToolInvoker>();

        logger.ToolCallFinished("Read", "succeeded", 3);
        logger.LogInformation("information");

        Assert.Equal(["Information"], FileLines().Select(l => l.GetProperty("level").GetString()));
    }

    [Fact]
    public void ALevelFilter_DropsLowerEntriesFromTheFile_ButNeverFromTheSessionLog()
    {
        Configure(LogFile, ("default", "Warning"));
        var logger = Logger<FileLogProviderTests>();
        using var context = SessionLogContext.Bound(Path.Combine(_root, "sessions"), "s1");

        using (logger.BeginScope(context))
        {
            logger.StartupNote("an Information kind");
            logger.LoopStopped("Bash", 3, 3, null);
        }

        Assert.Equal(["loop"], FileLines().Select(l => l.GetProperty("event").GetString()));
        Assert.Equal(2, File.ReadAllLines(Path.Combine(_root, "sessions", "s1.log.jsonl")).Length);
    }

    [Fact]
    public void TheLongestPrefix_Wins_IgnoringCase()
    {
        Configure(LogFile, ("default", "Warning"), ("codeninja.MCP", "debug"), ("CodeNinja.Mcp.McpConnections.Other", "None"));

        Logger<McpConnections>().McpServerConnected("srv", 1);
        Logger<ToolInvoker>().ToolCallFinished("Read", "succeeded", 3);

        Assert.Equal(["mcp-server-connected"], FileLines().Select(l => l.GetProperty("event").GetString()));
    }

    [Fact]
    public void EntriesBeforeTheSettings_AreHeld_ThenWrittenInOrder_AsTheLevelsAllow()
    {
        var logger = Logger<FileLogProviderTests>();
        logger.LogDebug("held debug");
        logger.LogInformation("held information");
        logger.LogWarning("held warning");
        Assert.False(File.Exists(LogFile));

        Configure(LogFile, ("default", "Information"));
        logger.LogError("after");

        Assert.Equal(["held information", "held warning", "after"], FileLines().Select(l => l.GetProperty("message").GetString()));
    }

    [Fact]
    public void AtMostAThousandEntries_AreHeld()
    {
        var logger = Logger<FileLogProviderTests>();
        for (var i = 0; i < FileLogProvider.MaxHeld + 5; i++) logger.LogInformation("held {i}", i);

        Configure(LogFile);

        var lines = FileLines();
        Assert.Equal(FileLogProvider.MaxHeld, lines.Length);
        Assert.Equal($"held {FileLogProvider.MaxHeld - 1}", lines[^1].GetProperty("message").GetString());
    }

    [Fact]
    public void ThePath_ExpandsVariablesAndALeadingTilde()
    {
        var variable = "CN_FILE_LOG_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, Path.Combine(_root, "from-variable"));
        try
        {
            Assert.Null(Options.Configure(new LoggingSettings(File: "${" + variable + "}/cn.log")));
            Assert.Equal(Path.Combine(_root, "from-variable", "cn.log"), Options.FilePath);

            Assert.Null(Options.Configure(new LoggingSettings(File: "~/logs/cn.log")));
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "logs", "cn.log"), Options.FilePath);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("logs/cn.log", "not an absolute path or one starting with ~/")]
    [InlineData("~", "not an absolute path or one starting with ~/")]
    [InlineData("~other/cn.log", "not an absolute path or one starting with ~/")]
    [InlineData("${CN_FILE_LOG_TEST_DEFINITELY_UNSET}/cn.log", "environment variable 'CN_FILE_LOG_TEST_DEFINITELY_UNSET' is not set")]
    [InlineData("{root}", "is a directory")]
    public void AFileThatCannotBeUsed_IsReported_AndMeansNoFile(string file, string problem)
    {
        Assert.Equal(problem, Options.Configure(new LoggingSettings(File: file.Replace("{root}", _root))));

        Assert.Null(Options.FilePath);
        Logger<FileLogProviderTests>().LogWarning("lost");
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void AWildcardCategory_IsMatchedAsDotNetDoes()
    {
        Configure(LogFile, ("default", "Warning"), ("CodeNinja.*Connector", "Debug"));

        Logger<McpConnector>().McpServerConnected("srv", 1);
        Logger<ToolInvoker>().ToolCallFinished("Read", "succeeded", 3);

        Assert.Equal(["mcp-server-connected"], FileLines().Select(l => l.GetProperty("event").GetString()));
    }

    [Fact]
    public void ApplyingSettingsAgain_ReloadsTheLevels()
    {
        var logger = Logger<FileLogProviderTests>();
        Configure(LogFile, ("default", "Warning"));
        logger.LogInformation("dropped");

        Configure(LogFile, ("default", "Information"));
        logger.LogInformation("written");

        Assert.Equal(["written"], FileLines().Select(l => l.GetProperty("message").GetString()));
    }

    [Fact]
    public void AnEntryThatReachesTheProviderPastTheLevels_IsCheckedAgain()
    {
        var provider = _services.GetServices<ILoggerProvider>().OfType<FileLogProvider>().Single();
        Configure(LogFile, ("default", "Warning"));

        // An entry the factory let through by the rules from before the settings, as one on its way while they were applied.
        var logger = provider.CreateLogger("late");
        logger.LogInformation("too low for the new levels");
        logger.LogWarning("high enough");

        Assert.Equal(["high enough"], FileLines().Select(l => l.GetProperty("message").GetString()));
    }

    [Fact]
    public void OnUnix_TheFileIsTheOwnersAlone_AndSoAreTheFoldersItCreates()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Configure(LogFile);
        Logger<FileLogProviderTests>().LogWarning("private");

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(LogFile));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(LogFile)!));
    }

    [Fact]
    public async Task WhileAnotherProcessHoldsTheFileLock_ALineIsDropped_AndWrittenOnceItIsFree()
    {
        // File locks belong to a process on Linux, so another process holds this one (python3, as the e2e harness uses).
        if (!OperatingSystem.IsLinux() || ExecutableSearch.FindOnPath("python3") is null)
        {
            return;
        }

        Configure(LogFile);
        var logger = Logger<FileLogProviderTests>();
        logger.LogWarning("first");

        var holder = Process.Start(new ProcessStartInfo("python3")
        {
            ArgumentList =
            {
                "-c",
                "import fcntl, os, sys; fd = os.open(sys.argv[1], os.O_WRONLY); fcntl.lockf(fd, fcntl.LOCK_EX, 1, (1 << 63) - 2, 0); "
                + "print('locked', flush=True); sys.stdin.read()",
                LogFile
            },
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        })!;
        try
        {
            Assert.Equal("locked", await holder.StandardOutput.ReadLineAsync());
            logger.LogWarning("while locked");
        }
        finally
        {
            holder.StandardInput.Close();
            await holder.WaitForExitAsync();
        }

        logger.LogWarning("after");

        Assert.Equal(["first", "after"], FileLines().Select(l => l.GetProperty("message").GetString()));
    }

    [Fact]
    public void AnIoFailure_NeverReachesTheCaller()
    {
        var blocked = Path.Combine(_root, "blocked");
        File.WriteAllText(blocked, "");
        Configure(Path.Combine(blocked, "cn.log"));

        Logger<FileLogProviderTests>().LogWarning("lost");

        Assert.Equal("", File.ReadAllText(blocked));
    }
}
