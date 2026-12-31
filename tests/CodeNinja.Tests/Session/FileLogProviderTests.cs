using System.Diagnostics;
using System.Runtime.Versioning;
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
/// an MCP stderr record is written once per server per session; entries logged before the settings are applied are held
/// unformatted and then written or dropped; the levels never filter the session log; the file is written by a background
/// writer, so a held lock never stalls the caller; a file others can read is reported once; a path that cannot be opened
/// is a problem; and IO failures never reach the caller.
/// </summary>
public sealed class FileLogProviderTests : IDisposable
{
    private static readonly TimeSpan _idleWait = TimeSpan.FromSeconds(10);
    private readonly string _root = Directory.CreateTempSubdirectory("cn-file-log-").FullName;
    private readonly ServiceProvider _services;

    public FileLogProviderTests()
    {
        _services = new ServiceCollection().AddLogging(builder => builder.AddCodeNinjaLogging()).BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        foreach (var folder in Directory.GetDirectories(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(folder, FileAttributes.Normal);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        Directory.Delete(_root, recursive: true);
    }

    private FileLogOptions Options => _services.GetRequiredService<FileLogOptions>();

    private FileLogProvider Provider => _services.GetServices<ILoggerProvider>().OfType<FileLogProvider>().Single();

    private ILogger<T> Logger<T>() => _services.GetRequiredService<ILogger<T>>();

    private string LogFile => Path.Combine(_root, "logs", "cn.log");

    /// <summary>The file's lines once the writer has drained its queue.</summary>
    private JsonElement[] FileLines() => FileLines(Provider, LogFile);

    private static JsonElement[] FileLines(FileLogProvider provider, string file)
    {
        Assert.True(provider.WaitUntilIdle(_idleWait), "the writer did not drain its queue");

        return File.Exists(file)
            ? LockedFile.ReadAllLines(file).Select(l => JsonDocument.Parse(l).RootElement).ToArray()
            : [];
    }

    private static string[] Messages(IEnumerable<JsonElement> lines) => lines.Select(l => l.GetProperty("message").GetString()!).ToArray();

    private void Configure(string? file, params (string Category, string Level)[] levels) =>
        Options.Configure(new LoggingSettings(levels.Length == 0 ? null : levels.ToDictionary(l => l.Category, l => l.Level), file));

    [Fact]
    public void WithoutALogFile_NothingIsWritten_AndHeldEntriesAreDropped()
    {
        Logger<FileLogProviderTests>().LogWarning("before the settings");
        Configure(null, ("default", "Trace"));
        Logger<FileLogProviderTests>().LogWarning("after the settings");

        Assert.Empty(FileLines());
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
        var sessionLog = LockedFile.ReadAllLines(Path.Combine(_root, "sessions", "s1.log.jsonl"));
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
    public void AnMcpStderrRecord_IsWrittenOncePerServerPerSession_HoweverOftenItIsLogged()
    {
        Configure(LogFile);
        var logger = Logger<McpConnections>();
        using var first = SessionLogContext.Bound(Path.Combine(_root, "sessions"), "s1");
        using var second = SessionLogContext.Bound(Path.Combine(_root, "sessions"), "s2");

        using (logger.BeginScope(first))
        {
            for (var i = 0; i < 100; i++) logger.McpServerStderr(new McpStderrDiagnostic("srv"));
            logger.McpServerStderr(new McpStderrDiagnostic("other"));
        }

        using (logger.BeginScope(second))
        {
            logger.McpServerStderr(new McpStderrDiagnostic("srv"));
            logger.McpServerStderr(new McpStderrDiagnostic("srv"));
        }

        logger.McpServerStderr(new McpStderrDiagnostic("srv"));
        logger.McpServerStderr(new McpStderrDiagnostic("srv"));

        var lines = FileLines();
        Assert.Equal([("s1", "srv"), ("s1", "other"), ("s2", "srv"), (null, "srv")],
            lines.Select(l => (l.GetProperty("session").GetString(), l.GetProperty("fields").GetProperty("server").GetString())));
        Assert.All(lines, l => Assert.Equal("mcp", l.GetProperty("event").GetString()));
    }

    [Fact]
    public void AnMcpStderrRecord_HeldBeforeTheSettings_CountsForTheDeDuplication()
    {
        var logger = Logger<McpConnections>();
        logger.McpServerStderr(new McpStderrDiagnostic("srv"));
        logger.McpServerStderr(new McpStderrDiagnostic("srv"));

        Configure(LogFile);
        logger.McpServerStderr(new McpStderrDiagnostic("srv"));

        Assert.Single(FileLines());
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
        Assert.Equal(2, LockedFile.ReadAllLines(Path.Combine(_root, "sessions", "s1.log.jsonl")).Length);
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

        Assert.Equal(["held information", "held warning", "after"], Messages(FileLines()));
    }

    [Fact]
    public void EntriesHeldBeforeTheSettings_AreNotFormatted_UntilAFileIsKnown()
    {
        var logger = Logger<FileLogProviderTests>();
        for (var i = 0; i < FileLogProvider.MaxHeld; i++) logger.LogInformation("held {i}", i);
        Assert.Equal(0, Provider.LinesFormatted);

        Configure(null);

        Assert.Equal(0, Provider.LinesFormatted);
        Assert.Empty(FileLines());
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
        Assert.Equal(FileLogProvider.MaxHeld, Provider.LinesFormatted);
    }

    [Fact]
    public void ThePath_ExpandsVariables_AndTheFileIsCreatedWhenTheSettingsApply()
    {
        var variable = "CN_FILE_LOG_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, Path.Combine(_root, "from-variable"));
        try
        {
            Assert.Null(Options.Configure(new LoggingSettings(File: "${" + variable + "}/cn.log")));

            Assert.Equal(Path.Combine(_root, "from-variable", "cn.log"), Options.FilePath);
            Assert.True(File.Exists(Options.FilePath));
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
        Assert.Empty(FileLines());
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void AFileWhoseParentIsARegularFile_CannotBeOpened_AndMeansNoFile()
    {
        var blocked = Path.Combine(_root, "blocked");
        File.WriteAllText(blocked, "");

        var problem = Options.Configure(new LoggingSettings(File: Path.Combine(blocked, "cn.log")));

        Assert.StartsWith("cannot be opened for writing: ", problem);
        Assert.Null(Options.FilePath);
        Logger<FileLogProviderTests>().LogWarning("lost");
        Assert.Empty(FileLines());
        Assert.Equal("", File.ReadAllText(blocked));
    }

    [PlatformFact(Needs.Unix | Needs.Unprivileged)]
    [UnsupportedOSPlatform("windows")]
    public void AFileInAReadOnlyFolder_CannotBeOpened_AndMeansNoFile()
    {
        var readOnly = Path.Combine(_root, "read-only");
        Directory.CreateDirectory(readOnly);
        File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var problem = Options.Configure(new LoggingSettings(File: Path.Combine(readOnly, "cn.log")));

        Assert.StartsWith("cannot be opened for writing: ", problem);
        Assert.Null(Options.FilePath);
        Logger<FileLogProviderTests>().LogWarning("lost");
        Assert.Empty(FileLines());
        Assert.Empty(Directory.GetFiles(readOnly));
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

        Assert.Equal(["written"], Messages(FileLines()));
    }

    [Fact]
    public void AnEntryThatReachesTheProviderPastTheLevels_IsCheckedAgain()
    {
        var provider = Provider;
        Configure(LogFile, ("default", "Warning"));

        // An entry the factory let through by the rules from before the settings, as one on its way while they were applied.
        var logger = provider.CreateLogger("late");
        logger.LogInformation("too low for the new levels");
        logger.LogWarning("high enough");

        Assert.Equal(["high enough"], Messages(FileLines()));
    }

    [PlatformFact(Needs.Unix)]
    [UnsupportedOSPlatform("windows")]
    public void OnUnix_TheFileIsTheOwnersAlone_AndSoAreTheFoldersItCreates()
    {
        Configure(LogFile);
        Logger<FileLogProviderTests>().LogWarning("private");

        Assert.Single(FileLines());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(LogFile));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(LogFile)!));
    }

    [PlatformFact(Needs.Unix)]
    [UnsupportedOSPlatform("windows")]
    public void AnExistingFileOthersCanRead_IsUsedAsItIs_WithOneWarning()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
        File.WriteAllText(LogFile, "");
        const UnixFileMode mode0644 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.SetUnixFileMode(LogFile, mode0644);

        Assert.Null(Options.Configure(new LoggingSettings(File: LogFile), out var warning));
        Assert.Equal("readable by others (mode 0644); CodeNinja does not change it", warning);
        Assert.Null(Options.Configure(new LoggingSettings(File: LogFile), out var again));
        Assert.Null(again);

        Logger<FileLogProviderTests>().LogWarning("shared");

        Assert.Equal(["shared"], Messages(FileLines()));
        Assert.Equal(mode0644, File.GetUnixFileMode(LogFile));
    }

    [PlatformFact(Needs.Unix)]
    [UnsupportedOSPlatform("windows")]
    public void AnExistingPrivateFile_GetsNoWarning()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
        File.WriteAllText(LogFile, "");
        File.SetUnixFileMode(LogFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Assert.Null(Options.Configure(new LoggingSettings(File: LogFile), out var warning));

        Assert.Null(warning);
    }

    [PlatformFact(Needs.ByteRangeLocks | Needs.Python3)]
    [UnsupportedOSPlatform("macos")]
    public async Task WhileAnotherProcessHoldsTheFileLock_ALineIsDropped_AndWrittenOnceItIsFree()
    {
        Configure(LogFile);
        var logger = Logger<FileLogProviderTests>();
        logger.LogWarning("first");
        Assert.Equal(["first"], Messages(FileLines()));

        using var holder = await HoldLockAsync(LogFile);
        logger.LogWarning("while locked");

        // The writer gives the lock up after its wait; the lock is held until it has.
        Assert.True(SpinWait.SpinUntil(() => Provider.LinesDropped == 1, _idleWait), "the writer did not drop the line");
        Assert.False(Provider.LockUnsupported);
        await holder.ReleaseAsync();

        logger.LogWarning("after");

        Assert.Equal(["first", "after"], Messages(FileLines()));
    }

    [PlatformFact(Needs.ByteRangeLocks | Needs.Python3)]
    [UnsupportedOSPlatform("macos")]
    public async Task WhileAnotherProcessHoldsTheFileLock_TheCallerIsNotStalled_AndTheLineIsWrittenWhenItIsFree()
    {
        Configure(LogFile);
        var logger = Logger<FileLogProviderTests>();
        logger.LogWarning("first");
        Assert.Equal(["first"], Messages(FileLines()));

        using var holder = await HoldLockAsync(LogFile);
        var watch = Stopwatch.StartNew();
        logger.LogWarning("while locked");
        watch.Stop();
        await holder.ReleaseAsync();

        Assert.True(watch.ElapsedMilliseconds < 20, $"the call took {watch.ElapsedMilliseconds} ms");
        Assert.Equal(["first", "while locked"], Messages(FileLines()));
        Assert.Equal(0, Provider.LinesDropped);
    }

    [Fact]
    public void AFullQueue_DropsOnlyTheExcessAndStillBecomesIdle()
    {
        var options = new FileLogOptions();
        using var writing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var provider = new FileLogProvider(options, _ =>
        {
            writing.Set();
            release.Wait(_idleWait);
            throw new PlatformNotSupportedException(); // No real lock needed for this file.
        });
        options.Configure(new LoggingSettings(File: LogFile));
        var logger = provider.CreateLogger("test");
        try
        {
            logger.LogWarning("in progress");
            Assert.True(writing.Wait(_idleWait));
            for (var i = 0; i < FileLogProvider.QueueCapacity; i++) logger.LogWarning("queued");
            logger.LogWarning("overflow");
            Assert.Equal(1, provider.LinesDropped);
            Assert.False(provider.WaitUntilIdle(TimeSpan.Zero));
        }
        finally
        {
            release.Set();
        }

        Assert.True(provider.WaitUntilIdle(_idleWait));
        logger.LogWarning("after");
        Assert.True(provider.WaitUntilIdle(_idleWait));
        Assert.Equal(1, provider.LinesDropped);
        var lines = LockedFile.ReadAllLines(LogFile);
        Assert.Equal(FileLogProvider.QueueCapacity + 2, lines.Length);
        Assert.DoesNotContain(lines, line => line.Contains("overflow", StringComparison.Ordinal));
        Assert.Contains("after", lines[^1]);
    }

    [Fact]
    public void WhenEveryLockAttemptFails_ForAnotherReasonThanAHeldLock_TheWriterGoesOnWithoutALock()
    {
        var options = new FileLogOptions();
        var attempts = 0;
        using var provider = new FileLogProvider(options, _ =>
        {
            Interlocked.Increment(ref attempts);
            throw new IOException("no locks here");
        });
        options.Configure(new LoggingSettings(File: LogFile));
        var logger = provider.CreateLogger("test");

        // The round that finds no lock support costs its line; every later line is written without a lock, at once.
        logger.LogWarning("first");
        Assert.Empty(FileLines(provider, LogFile));
        Assert.True(provider.LockUnsupported);
        Assert.Equal(1, provider.LinesDropped);

        // Check the retry path directly, independently of thread-pool scheduling or filesystem speed.
        var firstRound = Volatile.Read(ref attempts);
        Assert.True(firstRound > 0);
        logger.LogWarning("second");
        Assert.Equal(["second"], Messages(FileLines(provider, LogFile)));
        Assert.Equal(firstRound, Volatile.Read(ref attempts));
        Assert.Equal(1, provider.LinesDropped);
    }

    [Fact]
    public void WhenTheLockIsHeld_TheWriterKeepsLocking()
    {
        var options = new FileLogOptions();
        // ERROR_LOCK_VIOLATION on Windows, EAGAIN on macOS and Linux.
        var held = OperatingSystem.IsWindows() ? 33 : OperatingSystem.IsMacOS() ? 35 : 11;
        using var provider = new FileLogProvider(options, _ => throw new IOException("held") { HResult = held });
        options.Configure(new LoggingSettings(File: LogFile));

        provider.CreateLogger("test").LogWarning("dropped");

        Assert.Empty(FileLines(provider, LogFile));
        Assert.Equal(1, provider.LinesDropped);
        Assert.False(provider.LockUnsupported);
    }

    [Fact]
    public void AnIoFailure_NeverReachesTheCaller()
    {
        Configure(LogFile);
        var logger = Logger<FileLogProviderTests>();
        logger.LogWarning("first");
        Assert.Equal(["first"], Messages(FileLines()));

        // The folder goes away under the writer: the line is lost and the file comes back with the next one.
        Directory.Delete(Path.GetDirectoryName(LogFile)!, recursive: true);
        logger.LogWarning("second");

        Assert.Equal(["second"], Messages(FileLines()));
    }

    /// <summary>Hold the writer's byte range from a second process until its stdin closes.</summary>
    [UnsupportedOSPlatform("macos")]
    private static async Task<LockHolder> HoldLockAsync(string file)
    {
        const string script = """
            import os, sys
            fd = os.open(sys.argv[1], os.O_WRONLY)
            offset = (1 << 63) - 2
            if os.name == 'nt':
                import msvcrt
                os.lseek(fd, offset, os.SEEK_SET)
                msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.lockf(fd, fcntl.LOCK_EX, 1, offset, os.SEEK_SET)
            print('locked', flush=True)
            sys.stdin.read()
            os.close(fd)
            """;
        var process = Process.Start(new ProcessStartInfo("python3", ["-I", "-c", script, file])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        })!;
        var holder = new LockHolder(process);
        try
        {
            Assert.Equal("locked", await process.StandardOutput.ReadLineAsync().WaitAsync(_idleWait));
            // Prove the native lock contends with FileStream.Lock before testing the asynchronous writer.
            using var probe = FileLogFile.Open(file);
            var busy = Assert.Throws<IOException>(() => probe.Lock(long.MaxValue - 1, 1));
            Assert.True(OperatingSystem.IsWindows() ? (busy.HResult & 0xFFFF) == 33 : busy.HResult is 11 or 13);
            return holder;
        }
        catch
        {
            holder.Dispose();
            throw;
        }
    }

    private sealed class LockHolder(Process process) : IDisposable
    {
        public async Task ReleaseAsync()
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(_idleWait);
            Assert.Equal(0, process.ExitCode);
        }

        public void Dispose()
        {
            using (process)
            {
                if (!process.HasExited) process.Kill();
                process.WaitForExit();
            }
        }
    }
}
