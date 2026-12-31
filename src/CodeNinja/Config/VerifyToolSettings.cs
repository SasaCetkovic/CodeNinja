using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace CodeNinja.Config;

public sealed partial record VerifyToolSettings(
    [property: JsonPropertyName("mode")] string? Mode = null,
    [property: JsonPropertyName("solution")] string? Solution = null,
    [property: JsonPropertyName("recipe")] VerifyRecipeSettings? Recipe = null)
{
    public const string Off = "off";
    public const string Live = "live";
    public const string Snapshot = "snapshot";
    internal const string ToolName = "Verify";
    internal const string ModeKey = "tools.verify.mode";
    internal const string SolutionKey = "tools.verify.solution";
    internal const string RecipeKey = "tools.verify.recipe";

    internal void ValidateLayer(string path, SensitiveFiles? sensitive = null)
    {
        if (Mode is not (null or Off or Live or Snapshot))
        {
            throw new SettingsValidationException(path, ModeKey, "Expected 'off', 'live' or 'snapshot'");
        }

        if (Solution is not null)
        {
            _ = SolutionParts(Solution, path);
        }

        Recipe?.Validate(path, sensitive);
    }

    internal void ValidateEffective(string settingsPath, string projectRoot, SensitiveFiles? sensitive = null)
    {
        ValidateLayer(settingsPath, sensitive);
        switch (Mode)
        {
            case Live when Recipe is not null:
                throw new SettingsValidationException(settingsPath, RecipeKey, "Live verification supports only a solution; explicit recipes require snapshot mode");
            case Snapshot when (Solution is null) == (Recipe is null):
                throw new SettingsValidationException(settingsPath, RecipeKey, "Snapshot verification requires exactly one of tools.verify.solution and tools.verify.recipe");
            case Live:
            case Snapshot when Solution is not null:
                _ = ValidateSolution(projectRoot, Solution, settingsPath);
                break;
        }
    }

    internal static string ValidateSolution(string projectRoot, string? solution, string settingsPath)
    {
        var parts = SolutionParts(solution, settingsPath);
        try
        {
            var root = ProjectTrust.Canonical(projectRoot);
            var current = root;
            for (var i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                var attributes = File.GetAttributes(current);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 || isDirectory != (i < parts.Length - 1))
                {
                    throw InvalidSolution(settingsPath);
                }
            }

            if (ProjectPaths.TryRelative(root, current) is { Length: > 0 } && IsUnlinkedRegularFile(current))
            {
                return current;
            }
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException or DllNotFoundException or EntryPointNotFoundException)
        {
            throw InvalidSolution(settingsPath);
        }

        throw InvalidSolution(settingsPath);
    }

    private static string[] SolutionParts(string? solution, string settingsPath)
    {
        // Forward slashes have the same meaning on every supported platform. Do not normalize '..'
        // away before walking components; it can cross a link on Unix or hide an unintended name.
        if (string.IsNullOrWhiteSpace(solution) || solution != solution.Trim() || solution.Any(char.IsControl) ||
            solution.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || Path.IsPathRooted(solution))
        {
            throw InvalidSolution(settingsPath);
        }

        var parts = solution.Split('/');
        var extension = Path.GetExtension(parts[^1]);
        if ((!extension.Equals(".sln", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase)) ||
            parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')))
        {
            throw InvalidSolution(settingsPath);
        }

        return parts;
    }

    private static SettingsValidationException InvalidSolution(string path) => new(path, SolutionKey,
        "Expected a regular checkout-relative .sln or .slnx file without links; use forward slashes for nested paths");

    // File.Exists and the managed attributes alone cannot distinguish Unix FIFOs from regular files
    // or check hard-link counts. Inspect metadata only: a FIFO must not block startup.
    internal static bool IsUnlinkedRegularFile(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            const uint typeAndLinks = 0x5;
            return Statx(-100, path, 0x100, typeAndLinks, out var s) == 0 && (s.Mask & typeAndLinks) == typeAndLinks &&
                (s.Mode & 0xf000) == 0x8000 && s.Links == 1;
        }
        if (OperatingSystem.IsMacOS())
        {
            DarwinStat s;
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? LStat64(path, out s) : LStat(path, out s);
            return result == 0 && (s.Mode & 0xf000) == 0x8000 && s.Links == 1;
        }
        if (OperatingSystem.IsWindows())
        {
            // Metadata only; OPEN_REPARSE_POINT avoids following a concurrently replaced leaf.
            using var handle = OpenWindows(path, 0, 7, 0, 3, 0x00200000, 0);
            return !handle.IsInvalid && GetFileInformation(handle, out var s) != 0 && s.Links == 1 &&
                ((FileAttributes)s.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
        }

        return false;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsInfo
    {
        [FieldOffset(0)] public uint Attributes;
        [FieldOffset(40)] public uint Links;
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int fd, string path, int flags, uint mask, out LinuxStat stat);
    [LibraryImport("libc", EntryPoint = "lstat", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LStat(string path, out DarwinStat stat);
    [LibraryImport("libc", EntryPoint = "lstat$INODE64", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LStat64(string path, out DarwinStat stat);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle OpenWindows(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle")]
    private static partial int GetFileInformation(SafeFileHandle file, out WindowsInfo info);
}
