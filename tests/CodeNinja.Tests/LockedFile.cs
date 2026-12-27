using System.Text;
using CodeNinja.Cli;

namespace CodeNinja.Tests;

/// <summary>
/// Read a closed file or a live log without denying the writer its existing access. An exclusively
/// held session transcript can only be read by its owner, never by opening a second handle.
/// </summary>
internal static class LockedFile
{
    private static StreamReader Open(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    public static string Read(string path)
    {
        using var reader = Open(path);
        return reader.ReadToEnd();
    }

    public static string[] ReadAllLines(string path)
    {
        using var reader = Open(path);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines.ToArray();
    }

    public static string Read(string path, Repl owner) => Encoding.UTF8.GetString(owner.ReadSessionSnapshot(path));
}
