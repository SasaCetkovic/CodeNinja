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

    internal static bool VerifyMounts(IEnumerable<string> lines)
    {
        var root = false;
        var tmp = false;
        var workspace = false;
        foreach (var line in lines)
        {
            // mountinfo has optional propagation fields between the mount options and "-".
            var fields = line.Split(' ');
            if (fields.Length < 10 || fields[^4] != "-" || !ExpectedMount(fields[4])) return false;
            switch (fields[4])
            {
                case "/":
                    if (root || !fields[5].Split(',').Contains("ro")) return false;
                    root = true;
                    break;
                case "/tmp":
                    if (tmp || fields[^3] != "tmpfs") return false;
                    tmp = true;
                    break;
                case "/workspace":
                    if (workspace) return false;
                    workspace = true;
                    break;
            }
        }
        return root && tmp && workspace;
    }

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
            return status.Contains("NoNewPrivs:\t1") && status.Contains("Seccomp:\t2")
                && status.Contains("CapBnd:\t0000000000000000")
                && status.Any(line => line.StartsWith("Uid:\t", StringComparison.Ordinal) && !line.StartsWith("Uid:\t0\t", StringComparison.Ordinal))
                && Directory.GetFileSystemEntries("/sys/class/net").SequenceEqual(["/sys/class/net/lo"])
                && VerifyMounts(File.ReadLines("/proc/self/mountinfo"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
