namespace CodeNinja.Config;

// A process property, never a project setting, session field, CLI assertion or environment variable.
// This checks the worker contract in addition to the launcher's Docker policy. The daemon, image and
// operator are trusted; this is not attestation against a malicious host.
internal static class ExecutionIsolation
{
    private static readonly Lazy<bool> Verified = new(VerifyWorker);

    internal static bool IsIsolated => Verified.Value;
    internal static string Status => IsIsolated ? "docker" : "local";

    private static bool ExpectedMount(string path) =>
        path is "/" or "/tmp" or "/workspace" or "/etc/hostname" or "/etc/hosts" or "/etc/resolv.conf"
            or "/proc" or "/sys" or "/dev" or "/dev/pts" or "/dev/shm" or "/dev/mqueue"
        || path.StartsWith("/proc/", StringComparison.Ordinal) || path.StartsWith("/sys/", StringComparison.Ordinal);

    private static bool VerifyWorker()
    {
        if (!OperatingSystem.IsLinux() || AppContext.BaseDirectory != "/opt/codeninja/" || !File.Exists("/.dockerenv"))
        {
            return false;
        }

        try
        {
            const string supervisor = "/usr/bin/python3\0-I\0-B\0/opt/codeninja/gateway.py\0";
            if (!File.ReadAllText("/proc/1/cmdline").StartsWith(supervisor, StringComparison.Ordinal))
            {
                return false;
            }

            var status = File.ReadAllLines("/proc/self/status");
            var mounts = File.ReadLines("/proc/self/mountinfo").Select(line => line.Split(' ')).ToArray();
            return status.Contains("NoNewPrivs:\t1") && status.Contains("Seccomp:\t2")
                && status.Contains("CapBnd:\t0000000000000000")
                && status.Any(line => line.StartsWith("Uid:\t", StringComparison.Ordinal) && !line.StartsWith("Uid:\t0\t", StringComparison.Ordinal))
                && Directory.GetFileSystemEntries("/sys/class/net").SequenceEqual(["/sys/class/net/lo"])
                && mounts.Any(m => m[4] == "/" && m[5].Split(',').Contains("ro"))
                && mounts.Any(m => m[4] == "/tmp" && m[^3] == "tmpfs")
                && mounts.Any(m => m[4] == "/workspace")
                && mounts.All(m => ExpectedMount(m[4]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
