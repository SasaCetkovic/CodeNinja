using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Prompts;

// Keep the original bytes so a project copy preserves any BOM stripped from Text.
public sealed record ResolvedPrompt(
    string Name,
    string Text,
    byte[] Bytes,
    PromptSource Source,
    string? Path);

public sealed record PromptListEntry(string Name, PromptSource Source, UserCopyState UserCopy);

public sealed record PromptListing(IReadOnlyList<PromptListEntry> Entries, IReadOnlyList<string> Warnings);

public sealed partial class PromptLibrary
{
    // The last shipped hash distinguishes a stale default from a user's edits.
    private const string _ManifestFileName = ".written.json";

    private const string _LockFileName = _ManifestFileName + ".lock";

    private const string _Extension = ".md";

    private const int _Eexist = 17; // Linux and macOS.

    private static readonly TimeSpan _lockRetryDelay = TimeSpan.FromMilliseconds(25);

    private static readonly UTF8Encoding _utf8NoBom = new(false);

    public PromptLibrary(string? userDirectory, string? projectDirectory)
    {
        UserDirectory = string.IsNullOrWhiteSpace(userDirectory) ? null : userDirectory;
        ProjectDirectory = string.IsNullOrWhiteSpace(projectDirectory) ? null : projectDirectory;
    }

    public static PromptLibrary BuiltIn { get; } = new(null, null);

    public string? UserDirectory { get; }

    public string? ProjectDirectory { get; }

    private string? ManifestPath => UserDirectory is null ? null : Path.Combine(UserDirectory, _ManifestFileName);

    public string? LockPath => UserDirectory is null ? null : Path.Combine(UserDirectory, _LockFileName);

    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(5);

    private string? UserPath(string name)
    {
        return UserDirectory is null ? null : Path.Combine(UserDirectory, ValidName(name) + _Extension);
    }

    public string? ProjectPath(string name)
    {
        return ProjectDirectory is null ? null : Path.Combine(ProjectDirectory, ValidName(name) + _Extension);
    }

    public bool HasProjectCopy(string name)
    {
        return ProjectPath(name) is { } path && IsFile(path);
    }

    public ResolvedPrompt Resolve(string? name)
    {
        var normalized = PromptVariants.Normalize(name);
        if (PromptVariants.IsValidName(normalized))
        {
            foreach (var (directory, source) in new[] { (ProjectDirectory, PromptSource.Project), (UserDirectory, PromptSource.User) })
            {
                if (directory is null)
                {
                    continue;
                }

                var path = Path.Combine(directory, normalized + _Extension);
                var bytes = ReadIfExists(path);

                if (bytes is not null)
                {
                    return new ResolvedPrompt(normalized, Decode(bytes), bytes, source, path);
                }
            }

            if (PromptVariants.TryGetShipped(normalized, out var shipped))
            {
                return new ResolvedPrompt(normalized, shipped, _utf8NoBom.GetBytes(shipped), PromptSource.BuiltIn, null);
            }
        }

        throw new UnknownPromptException(normalized, ProjectDirectory, UserDirectory);
    }

    public IReadOnlyList<string> Seed()
    {
        var warnings = new List<string>();

        if (UserDirectory is null)
        {
            return warnings;
        }

        try
        {
            Directory.CreateDirectory(UserDirectory);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            warnings.Add($"warning: cannot write prompt folder '{UserDirectory}': {ex.Message}; using the built-in prompts");

            return warnings;
        }

        var shipped = PromptVariants.ShippedNames.Select(name =>
        {
            PromptVariants.TryGetShipped(name, out var text);

            return new ShippedCopy(name, Path.Combine(UserDirectory, name + _Extension), _utf8NoBom.GetBytes(text!));
        }).ToList();

        // An up-to-date folder shouldn't have to wait for the lock or create a lock file.
        var planned = ReadManifest();

        if (shipped.All(prompt => Plan(prompt, planned, out _) == SeedStep.Keep))
        {
            return warnings;
        }

        FileStream folderLock;
        try
        {
            folderLock = AcquireLock();
        }
        catch (PromptException ex)
        {
            warnings.Add("warning: " + ex.Message);

            return warnings;
        }

        using (folderLock)
        {
            SeedUnderLock(shipped, warnings);
        }

        return warnings;
    }

    private void SeedUnderLock(List<ShippedCopy> shipped, List<string> warnings)
    {
        // Another writer may have updated the manifest or copies while we waited for the lock.
        var manifest = ReadManifest();
        var changed = false;
        foreach (var prompt in shipped)
        {
            if (!SeedCopy(prompt, manifest, warnings))
            {
                continue;
            }

            var shippedHash = Hash(prompt.Bytes);
            if (!manifest.TryGetValue(prompt.Name, out var previous) || previous != shippedHash)
            {
                manifest[prompt.Name] = shippedHash;
                changed = true;
            }
        }

        if (changed)
        {
            try
            {
                WriteManifest(manifest);
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                warnings.Add($"warning: cannot write prompt manifest '{ManifestPath}': {ex.Message}; " +
                             "the prompt files were written and are recorded at the next start");
            }
        }
    }

    private bool SeedCopy(ShippedCopy prompt, Dictionary<string, string> manifest, List<string> warnings)
    {
        var step = Plan(prompt, manifest, out var current);

        if (step == SeedStep.Keep)
        {
            return false;
        }

        if (step == SeedStep.Record)
        {
            return true;
        }

        bool published;
        try
        {
            published = step == SeedStep.Create
                ? AtomicWrite(prompt.Path, prompt.Bytes, Publication.CreateOnly)
                : AtomicWrite(prompt.Path, prompt.Bytes, Publication.ReplaceIfUnchanged, current);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            warnings.Add($"warning: cannot write prompt '{prompt.Path}': {ex.Message}");

            return false;
        }

        // A concurrent edit must not be recorded as the shipped default.
        return published || Holds(prompt.Path, prompt.Bytes);
    }

    private static SeedStep Plan(ShippedCopy prompt, Dictionary<string, string> manifest, out byte[]? current)
    {
        current = null;
        try
        {
            current = ReadIfExists(prompt.Path);
        }
        catch (PromptException)
        {
            return SeedStep.Keep; // It cannot be compared, so it counts as edited.
        }

        if (current is null)
        {
            return SeedStep.Create;
        }

        var shippedHash = Hash(prompt.Bytes);
        manifest.TryGetValue(prompt.Name, out var recorded);

        if (current.AsSpan().SequenceEqual(prompt.Bytes))
        {
            return recorded == shippedHash ? SeedStep.Keep : SeedStep.Record;
        }

        return recorded is not null && recorded != shippedHash && recorded == Hash(current) ? SeedStep.Upgrade : SeedStep.Keep;
    }

    public PromptListing List()
    {
        var warnings = new List<string>();
        var names = new SortedSet<string>(PromptVariants.ShippedNames, StringComparer.Ordinal);
        names.UnionWith(FileNames(UserDirectory, warnings));
        names.UnionWith(FileNames(ProjectDirectory, warnings));

        var manifest = ReadManifest();
        var entries = new List<PromptListEntry>(names.Count);
        foreach (var name in names)
        {
            entries.Add(ListEntry(name, manifest, warnings));
        }

        return new PromptListing(entries, warnings);
    }

    private PromptListEntry ListEntry(string name, Dictionary<string, string> manifest, List<string> warnings)
    {
        var projectPath = ProjectDirectory is null ? null : Path.Combine(ProjectDirectory, name + _Extension);
        var userPath = UserDirectory is null ? null : Path.Combine(UserDirectory, name + _Extension);
        var hasUser = userPath is not null && IsListedFile(userPath, warnings);
        var hasProject = projectPath is not null && IsListedFile(projectPath, warnings);
        var source = (hasProject, hasUser) switch
        {
            (true, _) => PromptSource.Project,
            (false, true) => PromptSource.User,
            _ => PromptSource.BuiltIn
        };

        return new PromptListEntry(name, source, UserCopy(name, hasUser ? userPath : null, manifest, warnings));
    }

    // Unlike seeding, an explicit reset may discard user edits.
    public string Reset(string name)
    {
        var normalized = ValidName(name);

        if (!PromptVariants.TryGetShipped(normalized, out var text))
        {
            throw new ArgumentException($"'{normalized}' is not a shipped prompt.", nameof(name));
        }

        var path = RequireUserPath(normalized);
        var bytes = _utf8NoBom.GetBytes(text);
        CreateFolder(UserDirectory!);
        using (AcquireLock())
        {
            WritePrompt(path, bytes, Publication.Replace);
            Record(path, normalized, bytes);
        }

        return path;
    }

    public string EnsureUserCopy(string name)
    {
        var normalized = ValidName(name);
        var path = RequireUserPath(normalized);

        if (IsFile(path))
        {
            return path;
        }

        CreateFolder(UserDirectory!);
        using (AcquireLock())
        {
            if (!PromptVariants.TryGetShipped(normalized, out var text))
            {
                WritePrompt(path, [], Publication.CreateOnly);
            }
            else
            {
                var bytes = _utf8NoBom.GetBytes(text);
                if (WritePrompt(path, bytes, Publication.CreateOnly) || Holds(path, bytes))
                {
                    Record(path, normalized, bytes);
                }
            }
        }

        return path;
    }

    // Project copies need no lock: there's no shared manifest and creation won't overwrite a concurrent edit.
    public string EnsureProjectCopy(string name)
    {
        var normalized = ValidName(name);
        var path = ProjectPath(normalized) ?? throw new PromptException("cannot create a project prompt: the project folder is unknown");

        if (IsFile(path))
        {
            return path;
        }

        byte[] bytes;
        try
        {
            bytes = Resolve(normalized).Bytes;
        }
        catch (UnknownPromptException)
        {
            bytes = [];
        }

        CreateFolder(ProjectDirectory!);
        WritePrompt(path, bytes, Publication.CreateOnly);

        return path;
    }

    private static string Hash(ReadOnlySpan<byte> bytes)
    {
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static string ValidName(string name)
    {
        var normalized = PromptVariants.Normalize(name);

        return PromptVariants.IsValidName(normalized)
            ? normalized
            : throw new ArgumentException($"Invalid prompt name '{normalized}'.", nameof(name));
    }

    private string RequireUserPath(string normalized)
    {
        return UserPath(normalized) ?? throw new PromptException("cannot write a user prompt: the user prompt folder is unknown");
    }

    // Read under the folder lock to preserve entries added by other writers.
    private void Record(string path, string name, byte[] bytes)
    {
        var manifest = ReadManifest();
        var hash = Hash(bytes);

        if (manifest.TryGetValue(name, out var recorded) && recorded == hash)
        {
            return;
        }

        manifest[name] = hash;
        try
        {
            WriteManifest(manifest);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            throw new PromptException(
                $"cannot write prompt manifest '{ManifestPath}': {ex.Message}; '{path}' was written and is recorded at the next start",
                ex);
        }
    }

    private FileStream AcquireLock()
    {
        var path = LockPath!;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException
                                             and not PathTooLongException)
            {
                // Another process (or another library in this one) holds the lock.
                if (Stopwatch.GetElapsedTime(started) >= LockTimeout)
                {
                    throw new PromptException(
                        $"cannot lock prompt folder '{UserDirectory}': another CodeNinja process holds '{path}'",
                        ex);
                }
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                throw new PromptException($"cannot lock prompt folder '{UserDirectory}': {ex.Message}", ex);
            }

            Thread.Sleep(_lockRetryDelay);
        }
    }

    private static void CreateFolder(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            throw new PromptException($"cannot write prompt folder '{directory}': {ex.Message}", ex);
        }
    }

    private bool WritePrompt(string path, byte[] bytes, Publication publication)
    {
        try
        {
            return AtomicWrite(path, bytes, publication);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            throw new PromptException($"cannot write prompt '{path}': {ex.Message}", ex);
        }
    }

    private UserCopyState UserCopy(string name, string? userPath, Dictionary<string, string> manifest, List<string> warnings)
    {
        if (userPath is null)
        {
            return UserCopyState.Missing;
        }

        if (!PromptVariants.TryGetShipped(name, out var text))
        {
            return UserCopyState.Added;
        }

        var shipped = _utf8NoBom.GetBytes(text);
        byte[]? current;
        try
        {
            current = ReadIfExists(userPath);
        }
        catch (PromptException ex)
        {
            warnings.Add("warning: " + ex.Message);
            current = null;
        }

        if (current is not null && current.AsSpan().SequenceEqual(shipped))
        {
            return UserCopyState.Unedited;
        }

        return manifest.TryGetValue(name, out var recorded) && recorded != Hash(shipped)
            ? UserCopyState.EditedDefaultChanged
            : UserCopyState.Edited;
    }

    private static IEnumerable<string> FileNames(string? directory, List<string> warnings)
    {
        if (directory is null || !Directory.Exists(directory))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(directory, "*" + _Extension)
                .Select(Path.GetFileName)
                .Where(file => file!.EndsWith(_Extension, StringComparison.Ordinal))
                .Select(file => file![..^_Extension.Length])
                .Where(PromptVariants.IsValidName)
                .Where(name => IsListedFile(Path.Combine(directory, name + _Extension), warnings))
                .ToList();
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            warnings.Add($"warning: cannot read prompt folder '{directory}': {ex.Message}");

            return [];
        }
    }

    private static bool IsListedFile(string path, List<string> warnings)
    {
        try
        {
            return IsFile(path);
        }
        catch (PromptException ex)
        {
            var warning = "warning: " + ex.Message;
            if (!warnings.Contains(warning))
            {
                warnings.Add(warning);
            }

            return false;
        }
    }

    // Without a reliable hash we must assume any difference from the shipped text is a user edit.
    private Dictionary<string, string> ReadManifest()
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = ManifestPath;

        if (path is null || !File.Exists(path))
        {
            return entries;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(File.ReadAllBytes(path), CommonJsonContext.Default.DictionaryStringString);
            foreach (var (name, hash) in parsed ?? [])
            {
                if (hash is not null)
                {
                    entries[name] = hash;
                }
            }

            return entries;
        }
        catch (Exception ex) when (ex is JsonException || IsFileSystemFailure(ex))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private void WriteManifest(Dictionary<string, string> entries)
    {
        AtomicWrite(
            ManifestPath!,
            JsonSerializer.SerializeToUtf8Bytes(new SortedDictionary<string, string>(entries, StringComparer.Ordinal), CommonJsonContext.Default.SortedDictionaryStringString),
            Publication.Replace);
    }

    private static byte[]? ReadIfExists(string path)
    {
        if (!IsFile(path))
        {
            return null;
        }

        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            throw new PromptException($"cannot read prompt '{path}': {ex.Message}", ex);
        }
    }

    private static bool Holds(string path, byte[] bytes)
    {
        try
        {
            return ReadIfExists(path) is { } current && current.AsSpan().SequenceEqual(bytes);
        }
        catch (PromptException)
        {
            return false;
        }
    }

    private static string Decode(byte[] bytes)
    {
        ReadOnlySpan<byte> span = bytes;
        ReadOnlySpan<byte> bom = [0xEF, 0xBB, 0xBF];
        if (span.StartsWith(bom))
        {
            span = span[bom.Length..];
        }

        return _utf8NoBom.GetString(span);
    }

    // File.Exists hides access errors, which would silently select a lower-priority prompt.
    private static bool IsFile(string path)
    {
        try
        {
            var target = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;

            return (File.GetAttributes(target) & FileAttributes.Directory) == 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            throw new PromptException($"cannot read prompt '{path}': {ex.Message}", ex);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            return false;
        }
    }

    private bool AtomicWrite(string path, byte[] bytes, Publication publication, byte[]? expected = null)
    {
        // Renaming over a symlink would replace the link itself. Stage the file beside its target for an atomic rename.
        var target = ResolveLink(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(target))!;
        var temp = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }

            if (publication == Publication.CreateOnly)
            {
                return PublishNew(temp, target);
            }

            if (!OperatingSystem.IsWindows() && File.Exists(target))
            {
                try
                {
                    File.SetUnixFileMode(temp, File.GetUnixFileMode(target));
                }
                catch (Exception ex) when (IsFileSystemFailure(ex))
                {
                }
            }

            // Editors do not take the lock, and no rename compares and swaps: the check directly precedes the rename.
            if (publication == Publication.ReplaceIfUnchanged && !StillHolds(target, expected!))
            {
                return false;
            }

            File.Move(temp, target, overwrite: true);

            return true;
        }
        finally
        {
            // Gone already after a rename; still there after a hard link, a kept target or a failure.
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
            }
        }
    }

    // A hard link exposes only complete content and fails if another writer claimed the name first.
    private static bool PublishNew(string temp, string target)
    {
        if (!OperatingSystem.IsWindows() && PublishByLink(temp, target) is { } linked)
        {
            return linked;
        }

        try
        {
            File.Move(temp, target, overwrite: false);

            return true;
        }
        catch (IOException) when (File.Exists(target))
        {
            return false;
        }
    }

    // A name collision is final (false). Only other link failures may fall back to a move (null).
    private static bool? PublishByLink(string temp, string target)
    {
        try
        {
            if (Link(temp, target) == 0)
            {
                return true;
            }

            if (Marshal.GetLastPInvokeError() == _Eexist)
            {
                return Directory.Exists(target) ? throw new IOException("a folder is at that path") : false;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }

        return null;
    }

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string oldPath, string newPath);

    private static bool StillHolds(string target, byte[] expected)
    {
        try
        {
            return File.ReadAllBytes(target).AsSpan().SequenceEqual(expected);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static string ResolveLink(string path)
    {
        var info = new FileInfo(path);

        if (info.LinkTarget is null)
        {
            return path;
        }

        return info.ResolveLinkTarget(true)?.FullName ?? path;
    }

    private static bool IsFileSystemFailure(Exception ex)
    {
        return ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException;
    }

    private sealed record ShippedCopy(string Name, string Path, byte[] Bytes);

    private enum SeedStep
    {
        Keep,
        Create,
        Upgrade,
        Record
    }

    private enum Publication
    {
        Replace,
        CreateOnly,
        ReplaceIfUnchanged
    }
}
