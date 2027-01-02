using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

internal sealed partial class DockerSession(
    int port,
    string model,
    bool trusted,
    AgentMode mode,
    string format,
    string? prompt,
    string? harness = null,
    string? systemPrompt = null)
{
    private const string Image = "codeninja-isolation:1";
    private static readonly string[] DockerLocations = ["/usr/bin/docker", "/usr/local/bin/docker", "/opt/homebrew/bin/docker"];
    private static readonly string[] WorkerEnvironment =
    [
        "-i", "PATH=/usr/local/bin:/usr/bin:/bin", "HOME=/tmp/home", "XDG_CONFIG_HOME=/tmp/home/.config",
        "XDG_STATE_HOME=/tmp/home/.local/state", "CODENINJA_PROJECT_ROOT=/workspace", "LC_ALL=C.UTF-8",
        "DOTNET_CLI_TELEMETRY_OPTOUT=1", "DOTNET_NOLOGO=1", "TERM=xterm-256color"
    ];

    internal static string ProjectDirectory => Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT") is { Length: > 0 } path
        ? path : Directory.GetCurrentDirectory();

    internal async Task<int> RunAsync(IStandardStreams streams, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = CanonicalPath(ProjectDirectory);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var uid = GetEffectiveUserId();
        var executable = DockerLocations.FirstOrDefault(File.Exists);
        if (executable == null || uid == 0)
        {
            streams.Error.WriteLine("Docker isolation requires a local Docker installation and a non-root user. No local fallback.");
            return 2;
        }

        if (!Directory.Exists(root) || !SafeMount(root, CanonicalPath(home)))
        {
            streams.Error.WriteLine("Docker isolation requires a dedicated project directory, not a home or system directory. Avoid commas, quotes and control characters.");
            return 2;
        }

        var name = "codeninja-isolated-" + Guid.NewGuid().ToString("N");
        var user = FormattableString.Invariant($"{uid}:{GetEffectiveGroupId()}");
        var start = StartInfo(executable, ContainerArgs(name, user, root));
        start.RedirectStandardInput = start.RedirectStandardOutput = true;
        using var supervisor = Process.Start(start) ?? throw new IOException();
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(60));
            var fromWorker = supervisor.StandardOutput.BaseStream;
            var toWorker = supervisor.StandardInput.BaseStream;
            var ready = new byte[4];
            await fromWorker.ReadExactlyAsync(ready, startup.Token);
            var tty = prompt is null && !streams.IsInputRedirected && !streams.IsOutputRedirected;
            if (WorkerArgs(name, tty, ready, streams.Error) is not { } arguments) return 2;
            var exec = StartInfo(executable, arguments);
            exec.RedirectStandardInput = prompt is not null;
            using var worker = Process.Start(exec) ?? throw new IOException();
            using var active = CancellationTokenSource.CreateLinkedTokenSource(token);
            var relay = IsolatedModelRelay.ServeAsync(fromWorker, toWorker, port, model, active.Token);
            try
            {
                if (prompt is not null)
                {
                    await worker.StandardInput.WriteAsync(prompt.AsMemory(), token);
                    worker.StandardInput.Close();
                }

                var exit = worker.WaitForExitAsync(token);
                await await Task.WhenAny(exit, relay);
                return worker.ExitCode;
            }
            finally
            {
                Stop(worker);
                await active.CancelAsync();
                try { await relay; }
                catch (OperationCanceledException) when (active.IsCancellationRequested) { }
            }
        }
        finally
        {
            // Stop the creator first: an early cancellation can otherwise race a successful
            // "No such container" cleanup against a still-starting docker run.
            try { await StopSupervisorAsync(supervisor); }
            finally { await RemoveAsync(executable, name, streams.Error); }
        }
    }

    internal static async Task StopSupervisorAsync(Process supervisor)
    {
        // Never use the session cancellation token for teardown. Even a failed pipe close must
        // not skip removal or hide the original startup/cancellation error.
        Stop(supervisor);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await supervisor.WaitForExitAsync(wait.Token);
            supervisor.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    internal string[] ContainerArgs(string name, string user, string root) =>
    [
        "run", "--rm", "--pull=never", "--interactive", "--name", name, "--user", user,
        "--network=none", "--read-only", "--cap-drop=ALL", "--security-opt=no-new-privileges",
        "--pids-limit=512", "--memory=2g", "--log-driver=none", "--workdir=/workspace",
        "--tmpfs=/tmp:rw,nosuid,nodev,size=512m,mode=1777",
        "--mount", $"type=bind,source={root},target=/workspace,bind-recursive=disabled" + (mode == AgentMode.Ask ? ",readonly" : ""),
        "--entrypoint=/usr/bin/env", Image, .. WorkerEnvironment,
        .. systemPrompt is null ? Array.Empty<string>() : ["CODENINJA_GATEWAY_READY=CN03"],
        "/usr/bin/python3", "-I", "-B", "/opt/codeninja/gateway.py", model, mode.ToWire()
    ];

    internal string[]? WorkerArgs(string name, bool tty, ReadOnlySpan<byte> ready, TextWriter error)
    {
        // CN02's CLI parser can print the entire unrecognized option, including its value.
        if (systemPrompt is not null && ready.SequenceEqual("CN02"u8))
        {
            error.WriteLine("--system-prompt requires an updated codeninja-isolation:1 image. Rebuild it from the matching CodeNinja checkout.");
            return null;
        }
        if (!ready.SequenceEqual(systemPrompt is null ? "CN02"u8 : "CN03"u8))
        {
            throw new InvalidDataException("Invalid isolation image.");
        }

        return
        [
            "exec", tty ? "-it" : "-i", name, "/usr/bin/env", .. WorkerEnvironment,
            "/usr/bin/dotnet", "/opt/codeninja/CodeNinja.dll", "--isolation-worker", "--profile", "isolated",
            trusted ? "--trust-project" : "--restricted", "--mode", mode.ToWire(), "--output-format", format,
            .. harness is null ? Array.Empty<string>() : ["--harness", harness],
            .. systemPrompt is null ? Array.Empty<string>() : ["--system-prompt=" + systemPrompt]
        ];
    }

    internal static ProcessStartInfo StartInfo(string executable, string[] arguments)
    {
        // Do not honor project-relative PATH entries, Docker contexts, proxy injection from
        // ~/.docker/config.json, plugin directories, alternate daemons or auth helpers.
        var info = new ProcessStartInfo(executable) { WorkingDirectory = "/", UseShellExecute = false };
        info.Environment.Clear();
        info.Environment["HOME"] = "/var/empty";
        info.Environment["PATH"] = "/usr/bin:/bin";
        info.ArgumentList.Add("--host=unix:///var/run/docker.sock");
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    private static readonly string[] SystemTrees =
    [
        "/run", "/dev", "/proc", "/sys", "/etc", "/boot", "/root", "/usr", "/bin", "/sbin", "/lib", "/lib64",
        "/var/run", "/var/lib", "/var/log",
        // macOS realpath resolves /var to /private/var before the mount check.
        "/private/etc", "/private/var/run", "/private/var/lib", "/private/var/log", "/private/var/root", "/private/var/db",
        "/System", "/Library", "/Applications"
    ];

    internal static bool SafeMount(string path, string home) =>
        path.Length > 1 && path[0] == '/' && !path.Any(c => c is ',' or '"' || char.IsControl(c))
        // A dedicated project under a shared directory is fine; the shared root itself isn't.
        && path is not ("/home" or "/Users" or "/tmp" or "/private/tmp" or "/var/tmp" or "/private/var/tmp"
            or "/opt" or "/mnt" or "/media" or "/Volumes" or "/srv")
        && ProjectPaths.TryRelative(path, home) is null
        && ProjectPaths.TryRelative(home, path)?.Split('/')[0] is not
            (".ssh" or ".aws" or ".gnupg" or ".docker" or ".kube" or ".config" or ".local" or "Library")
        // Also reject ancestors: mounting /var would include /var/lib, for example.
        && !SystemTrees.Any(tree => ProjectPaths.TryRelative(tree, path) is not null || ProjectPaths.TryRelative(path, tree) is not null);

    internal static async Task RemoveAsync(string executable, string name, TextWriter error)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var remove = StartInfo(executable, ["rm", "--force", name]);
        remove.RedirectStandardOutput = remove.RedirectStandardError = true;
        try
        {
            while (!cleanup.IsCancellationRequested)
            {
                using var process = Process.Start(remove) ?? throw new IOException();
                try
                {
                    var detail = await process.StandardError.ReadToEndAsync(cleanup.Token);
                    await process.WaitForExitAsync(cleanup.Token);
                    if (process.ExitCode == 0 || detail.Contains("No such container", StringComparison.Ordinal))
                    {
                        return;
                    }

                    // --rm can already be removing the container after docker run exits.
                    // Confirm completion within the same cleanup deadline, not just the start of removal.
                    if (!detail.Contains($"removal of container {name} is already in progress", StringComparison.Ordinal)) break;
                }
                finally { Stop(process); }
                await Task.Delay(100, cleanup.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or OperationCanceledException) { }
        error.WriteLine($"Could not confirm Docker cleanup; check docker rm --force {name}.");
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    private static string CanonicalPath(string path)
    {
        var result = RealPath(path, IntPtr.Zero);
        if (result == IntPtr.Zero) throw new IOException("Cannot resolve project or home.");
        try { return Marshal.PtrToStringUTF8(result)!; }
        finally { Free(result); }
    }

    [LibraryImport("libc", EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr RealPath(string path, IntPtr output);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void Free(IntPtr pointer);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUserId();

    [LibraryImport("libc", EntryPoint = "getegid")]
    private static partial uint GetEffectiveGroupId();
}
