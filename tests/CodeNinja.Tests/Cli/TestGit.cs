using System.Diagnostics;
using System.Security.Cryptography;

namespace CodeNinja.Tests.Cli;

/// <summary>Runs real git for tests; commits use a fixed identity and no signing.</summary>
internal static class TestGit
{
    public static string Run(string directory, params string[] arguments) => Run(directory, null, arguments);

    public static string Run(string directory, IReadOnlyDictionary<string, string>? environment, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} exited {process.ExitCode}: {stderr.Result}");
        return stdout;
    }

    // Git marks loose objects read-only on Windows. Do not descend into linked directories in fixtures.
    public static void DeleteTempTree(string root)
    {
        if (OperatingSystem.IsWindows())
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
            {
                if (file.IsReadOnly) file.IsReadOnly = false;
            }
        }
        Directory.Delete(root, recursive: true);
    }

    public static void Commit(string repo)
    {
        Run(repo, "add", "-A");
        Run(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", "test");
    }

    /// <summary>Every directory and file under the repository's <c>.git</c>, with each file's SHA-256.</summary>
    public static List<string> Fingerprint(string repo)
    {
        string git = Path.Combine(repo, ".git");
        return Directory.EnumerateFileSystemEntries(git, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(git, path) + (Directory.Exists(path) ? "/"
                : " " + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Every ref of the repository with the object it points at, listed even when that object is missing.</summary>
    public static List<string> Refs(string repo) =>
        Lines(Run(repo, "for-each-ref", "--format=%(refname) %(objectname)"));

    /// <summary>Every file under the repository's <c>.git/logs</c>, each with its content.</summary>
    public static List<string> Reflogs(string repo)
    {
        string logs = Path.Combine(repo, ".git", "logs");
        if (!Directory.Exists(logs)) return [];
        return Directory.EnumerateFiles(logs, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(logs, path).Replace('\\', '/') + "\n" + File.ReadAllText(path))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The id of every object in the repository's object store, loose or packed.</summary>
    public static List<string> Objects(string repo) =>
        Lines(Run(repo, "cat-file", "--batch-all-objects", "--batch-check=%(objectname)"));

    private static List<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToList();
}
