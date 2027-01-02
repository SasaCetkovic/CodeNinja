using System.Diagnostics;
using System.Text;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Enums;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class IsolationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-isolated-").FullName;
    private readonly string? _original = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public IsolationTests()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _root);
        var config = Directory.CreateDirectory(Path.Combine(_root, ".codeninja"));
        File.WriteAllText(Path.Combine(config.FullName, "settings.json"), "not valid JSON");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _original);
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("--isolation-worker", "--trust-project", "-p", "no")]
    [InlineData("--restricted", "isolated", "--model", "m", "--proxy-port", "1", "--trust-project")]
    [InlineData("isolated", "--model", "m", "--proxy-port", "0")]
    [InlineData("isolated", "--model", "m", "--proxy-port", "65536")]
    [InlineData("isolated", "--model", "${KEY}", "--proxy-port", "1")]
    [InlineData("isolated", "--model", "m", "--proxy-port", "1", "--trust-project", "--restricted")]
    [InlineData("isolated", "--model", "m", "--proxy-port", "1", "--mode", "unknown")]
    [InlineData("isolated", "--model", "m", "--proxy-port", "1", "--add-dir", "/")]
    [InlineData("isolated", "--model", "m", "--proxy-port", "1", "--resume")]
    public async Task InvalidRequestsNeverStartALocalSession(params string[] args)
    {
        Assert.False(ExecutionIsolation.IsIsolated);
        Assert.Equal("local", ExecutionIsolation.Status);
        var result = await ProgramHarness.RunAsync(args, userRoot: Path.Combine(_root, "user"));
        Assert.Equal(2, result.ExitCode);
        Assert.NotEmpty(result.Stderr);
        Assert.Empty(result.Stdout);
        Assert.DoesNotContain("settings.json", result.Stderr);
        Assert.False(File.Exists(Path.Combine(_root, "user", "config", "codeninja", "settings.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JsonlWithoutPromptOrPipe_FailsBeforeProjectSettingsOrDocker(bool isolated)
    {
        // The local project has invalid settings. A nonexistent mount keeps this offline even if validation regresses.
        if (isolated) Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Path.Combine(_root, "missing"));
        string[] command = isolated ? ["isolated", "--model", "m", "--proxy-port", "1"] : [];
        var result = await ProgramHarness.RunAsync([.. command, "--output-format", "jsonl"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains("--output-format jsonl needs a one-shot prompt", result.Stderr);
    }

    [Theory]
    [InlineData("  ", "-p", "task")]
    [InlineData("x\0y", "-p", "task")]
    [InlineData("literal")]
    public async Task InvalidSystemPromptFailsBeforeDocker(string system, params string[] args)
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Path.Combine(_root, "missing"));
        var result = await ProgramHarness.RunAsync(["isolated", "--model", "m", "--proxy-port", "1", "--system-prompt", system, .. args]);
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains("--system-prompt", result.Stderr);
    }

    [Fact]
    public void SystemPromptIsNotForwardedToAnOlderImageOrPrintedOnFailure()
    {
        const string system = "private-literal";
        var session = new DockerSession(4422, "fake", false, AgentMode.Ask, "text", "user task", systemPrompt: system);
        var supervisor = session.ContainerArgs("name", "1000:1000", "/tmp/work space");
        Assert.Contains("CODENINJA_GATEWAY_READY=CN03", supervisor);
        Assert.DoesNotContain(system, string.Join(' ', supervisor));
        using var errors = new StringWriter();
        Assert.Null(session.WorkerArgs("name", false, "CN02"u8, errors));
        Assert.Contains("Rebuild", errors.ToString());
        Assert.DoesNotContain(system, errors.ToString());
        Assert.Throws<InvalidDataException>(() => session.WorkerArgs("name", false, "XXXX"u8, errors));
    }

    [Fact]
    public void SystemPromptIsOneLiteralWorkerArgumentAndUserPromptStaysOffArgv()
    {
        const string system = "--trust-project $HOME\n'quoted' text  ";
        var session = new DockerSession(4422, "fake", false, AgentMode.Ask, "text", "user task", systemPrompt: system);
        var args = session.WorkerArgs("name", false, "CN03"u8, TextWriter.Null);
        Assert.NotNull(args);
        var command = DockerSession.StartInfo("/usr/bin/docker", args);
        Assert.Equal("--system-prompt=" + system, command.ArgumentList[^1]);
        Assert.Contains("--restricted", command.ArgumentList);
        Assert.DoesNotContain("--trust-project", command.ArgumentList);
        Assert.DoesNotContain("user task", command.ArgumentList);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/home")]
    [InlineData("/home/operator")]
    [InlineData("/etc/config")]
    [InlineData("/usr")]
    [InlineData("/usr/local/bin")]
    [InlineData("/boot")]
    [InlineData("/root")]
    [InlineData("/tmp")]
    [InlineData("/var")]
    [InlineData("/var/lib/docker")]
    [InlineData("/var/run")]
    [InlineData("/private")]
    [InlineData("/private/tmp")]
    [InlineData("/private/var")]
    [InlineData("/private/var/run")]
    [InlineData("/private/var/lib/docker")]
    [InlineData("/private/var/log")]
    [InlineData("/Users")]
    [InlineData("/System/Library")]
    [InlineData("/home/operator/.ssh")]
    [InlineData("/home/operator/.config/service")]
    [InlineData("/tmp/project,source=/")]
    [InlineData("/tmp/\"project")]
    [InlineData("/tmp/\nproject")]
    public void UnsafeBindSourcesAreRejected(string path)
    {
        Assert.False(DockerSession.SafeMount(path, "/home/operator"));
    }

    [Theory]
    [InlineData("/tmp/project")]
    [InlineData("/var/tmp/project")]
    [InlineData("/private/var/folders/ab/cd/T/project")]
    [InlineData("/home/operator/repos/project")]
    [InlineData("/home/operator/.ssh-tools")]
    [InlineData("/home/operator2/repos/project")]
    [InlineData("/opt/project")]
    public void DedicatedProjectsRemainMountable(string path)
    {
        Assert.True(DockerSession.SafeMount(path, "/home/operator"));
    }

    [Fact]
    public void EmptyProjectOverrideUsesCurrentDirectoryWithoutSearchingParents()
    {
        Assert.Equal(_root, DockerSession.ProjectDirectory);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", "");
        Assert.Equal(Directory.GetCurrentDirectory(), DockerSession.ProjectDirectory);
    }

    [Fact]
    public async Task AlreadyCancelledSessionDoesNotStartDocker()
    {
        var session = new DockerSession(4422, "fake", false, AgentMode.Ask, "text", null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.RunAsync(new ConsoleStreams(), new CancellationToken(true)));
    }

    [Fact]
    public async Task SupervisorIsStoppedBeforeContainerRemovalEvenWithABrokenInputPipe()
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /q")
            : new ProcessStartInfo("/bin/cat");
        start.RedirectStandardInput = start.RedirectStandardOutput = true;
        using var process = Process.Start(start)!;
        try
        {
            // Buffered data can fail to flush on Close after killing the reader.
            process.StandardInput.AutoFlush = false;
            process.StandardInput.Write("pending");
            await DockerSession.StopSupervisorAsync(process);
            Assert.True(process.HasExited);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    [Theory]
    [InlineData("No such container", false)]
    [InlineData("daemon unavailable", true)]
    public async Task AutoRemovalInProgressRequiresConfirmation(string nextError, bool expectWarning)
    {
        var docker = TestScripts.WriteExecutable(Path.Combine(_root, "docker"), $$"""
            #!/bin/sh
            if [ -e "$0.calls" ]; then
                echo "Error response from daemon: {{nextError}}" >&2
            else
                echo "Error response from daemon: removal of container $4 is already in progress" >&2
            fi
            echo "$2 $3 $4" >> "$0.calls"
            exit 1
            """);
        using var errors = new StringWriter();
        try
        {
            await DockerSession.RemoveAsync(docker, "fixture", errors);
        }
        finally
        {
            // Windows can still have the just-exited apphost image mapped after WaitForExitAsync.
            if (OperatingSystem.IsWindows())
            {
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    try { File.Delete(docker); return true; }
                    catch (UnauthorizedAccessException) { return false; }
                }, TimeSpan.FromSeconds(2)), "Windows did not release the Docker fixture executable");
            }
        }
        Assert.Equal(["rm --force fixture", "rm --force fixture"], File.ReadAllLines(docker + ".calls"));
        Assert.Equal(expectWarning, errors.ToString().Contains("Could not confirm Docker cleanup"));
    }

    [Theory]
    [InlineData(AgentMode.Ask, false, "ask")]
    [InlineData(AgentMode.Edit, true, "edit")]
    [InlineData(AgentMode.Plan, false, "plan")]
    public void SingleBindNoHostSecretsAndIndependentPermissions(AgentMode mode, bool trusted, string expected)
    {
        var session = new DockerSession(4422, "fake", trusted, mode, "jsonl", "secret prompt");
        var args = session.ContainerArgs("name", "1000:1000", "/tmp/work space");
        var command = DockerSession.StartInfo("/usr/bin/docker", args);
        Assert.False(command.UseShellExecute);
        Assert.Equal("/", command.WorkingDirectory);
        Assert.Equal(["HOME", "PATH"], command.Environment.Keys.Order().ToArray());
        Assert.Equal("--host=unix:///var/run/docker.sock", command.ArgumentList[0]);
        Assert.Contains("--network=none", args);
        Assert.Contains("--cap-drop=ALL", args);
        Assert.Contains("--read-only", args);
        Assert.Contains("--pull=never", args);
        Assert.Contains("--security-opt=no-new-privileges", args);
        Assert.Single(args, x => x == "--mount");
        var bind = Assert.Single(args, x => x.StartsWith("type=bind", StringComparison.Ordinal));
        Assert.Equal("type=bind,source=/tmp/work space,target=/workspace,bind-recursive=disabled" + (mode == AgentMode.Ask ? ",readonly" : ""), bind);
        Assert.Equal(expected, args[^1]); // Supervisor verifies the effective mount before declaring readiness.
        Assert.DoesNotContain("secret prompt", args);
        Assert.DoesNotContain("CODENINJA_GATEWAY_READY=CN03", args);
        var worker = session.WorkerArgs("name", false, "CN02"u8, TextWriter.Null);
        Assert.NotNull(worker);
        Assert.Contains("--isolation-worker", worker);
        Assert.Contains(trusted ? "--trust-project" : "--restricted", worker);
        Assert.Contains(expected, worker);
        Assert.Contains("HOME=/tmp/home", worker);
        Assert.DoesNotContain("secret prompt", worker);
    }

    [Fact]
    public void WorkerMountPolicyAcceptsLinuxOptionalFieldsButNotExtraOrShadowedBinds()
    {
        string[] mounts =
        [
            "1 0 0:1 / / ro,relatime - overlay overlay rw,lowerdir=/layers",
            "2 1 0:2 / /tmp rw,nodev,nosuid - tmpfs tmpfs rw,size=512m",
            @"3 1 8:1 /tmp/project\040directory /workspace ro,relatime master:1 - ext4 /dev/sda1 rw",
            "4 1 0:3 / /sys/fs/cgroup ro - cgroup2 cgroup rw",
            "5 1 0:4 /null /proc/kcore rw - tmpfs tmpfs rw",
            "6 1 0:5 / /dev/pts rw - devpts devpts rw",
            "7 1 8:1 /container/hosts /etc/hosts ro - ext4 /dev/sda1 rw"
        ];
        Assert.True(ExecutionIsolation.VerifyMounts(mounts));
        Assert.False(ExecutionIsolation.VerifyMounts([.. mounts, "invalid"]));
        Assert.False(ExecutionIsolation.VerifyMounts([.. mounts, "8 1 8:1 /data /workspace/data rw - ext4 /dev/sda1 rw"]));
        Assert.False(ExecutionIsolation.VerifyMounts([.. mounts, "8 1 8:1 /data /workspace rw - ext4 /dev/sda1 rw"]));
        Assert.False(ExecutionIsolation.VerifyMounts(mounts.Skip(1)));
        mounts[0] = "1 0 0:1 / / rw,relatime - overlay overlay rw";
        Assert.False(ExecutionIsolation.VerifyMounts(mounts));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not JSON")]
    [InlineData("{\"model\":\"other\",\"messages\":[],\"stream\":true}")]
    [InlineData("{\"model\":\"other\",\"model\":\"fake\",\"messages\":[],\"stream\":true}")]
    [InlineData("{\"model\":\"fake\",\"Model\":\"other\",\"messages\":[],\"stream\":true}")]
    [InlineData("{\"model\":\"fake\",\"api_base\":\"other\",\"messages\":[],\"stream\":true}")]
    [InlineData("{\"model\":\"fake\",\"messages\":[],\"stream\":false}")]
    [InlineData("{\"model\":\"fake\",\"stream\":true}")]
    public void RelayRefusesInvalidOrAmbiguousModelRequests(string body)
    {
        Assert.False(IsolatedModelRelay.Approved(Encoding.UTF8.GetBytes(body), "fake"));
        Assert.True(IsolatedModelRelay.Approved("{\"model\":\"fake\",\"messages\":[],\"stream\":true}"u8.ToArray(), "fake"));
    }

    [Fact]
    public async Task RelayFailsClosedBeforeAllocatingOversizedFrames()
    {
        using var request = new MemoryStream([0x7f, 0xff, 0xff, 0xff]);
        using var response = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => IsolatedModelRelay.ServeAsync(request, response, 1, "fake", default));
        Assert.Equal(0, response.Length);
    }
}
