using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Prompts;

/// <summary>Where an effective prompt text comes from.</summary>
public enum PromptSource
{
    BuiltIn,
    User,
    Project
}

/// <summary>
///     The state of a prompt's user copy: missing; unedited (its bytes equal the shipped text); edited; edited while the
///     shipped default has changed since CodeNinja last wrote the copy; or added (a user file whose name is not shipped).
/// </summary>
public enum UserCopyState
{
    Missing,
    Unedited,
    Edited,
    EditedDefaultChanged,
    Added
}

/// <summary>
///     An effective prompt: its normalized name, its text (UTF-8, a leading BOM dropped), the exact bytes it was read from
///     (the UTF-8 encoding of the shipped text for <see cref="PromptSource.BuiltIn" />), its source and its file path
///     (null for <see cref="PromptSource.BuiltIn" />).
/// </summary>
public sealed record ResolvedPrompt(
    string Name,
    string Text,
    byte[] Bytes,
    PromptSource Source,
    string? Path);

/// <summary>One <c>codeninja prompt list</c> row.</summary>
public sealed record PromptListEntry(string Name, PromptSource Source, UserCopyState UserCopy);

/// <summary>The <c>codeninja prompt list</c> rows in ordinal name order, and the warnings for folders or files it could not read.</summary>
public sealed record PromptListing(IReadOnlyList<PromptListEntry> Entries, IReadOnlyList<string> Warnings);

/// <summary>
///     The system-prompt variants in three tiers: the project's <c>.codeninja/prompts/&lt;name&gt;.md</c>, then the
///     user copy <c>&lt;user folder&gt;/&lt;name&gt;.md</c>, then the shipped text (<see cref="PromptVariants" />). Either folder
///     may be unknown (null); <see cref="BuiltIn" /> knows neither and so resolves the shipped text only.
///     <para>
///         A tier has a prompt when a file is at its path; a missing path, a dangling or looping link, a folder at the path and
///         a path through a regular file are no file, and the next tier is consulted. A path that may not be inspected (access
///         is denied) is an error and not a missing file: <see cref="PromptException" />,
///         <c>
///             cannot read prompt '&lt;path&gt;':
///             &lt;reason&gt;
///         </c>
///         .
///     </para>
///     <para>
///         <see cref="Seed" /> writes missing user copies from the shipped text and records what it wrote in
///         <c>&lt;user folder&gt;/.written.json</c> (<c>{"&lt;name&gt;":"&lt;lowercase SHA-256 hex of the bytes written&gt;"}</c>), so an
///         unedited copy follows a changed shipped text and an edited one is kept. Every write goes to a temporary file in the
///         target's folder, which is then published in one step; a symbolic link is written through, so it survives. Writes
///         are UTF-8 without a BOM. A missing copy is published create-only, so a file that appeared meanwhile is kept; an
///         upgrade replaces a copy only while it still holds the bytes that were read; <see cref="Reset" /> and the manifest
///         replace their target.
///     </para>
///     <para>
///         The writers of the user folder (<see cref="Seed" /> when it has something to write, <see cref="Reset" />, and
///         <see cref="EnsureUserCopy" /> when the copy is missing) hold an exclusive lock on
///         <c>&lt;user folder&gt;/.written.json.lock</c> and read the manifest and the copies again under it, so concurrent
///         writers keep each other's manifest entries. Nothing is written when the lock cannot be taken. The project folder has
///         no lock: a project copy is published create-only. A prompt is written before the manifest; when the manifest write
///         then fails, the copy equals the shipped text, so the next <see cref="Seed" /> records it.
///     </para>
///     Files are read on every call: nothing is cached, so the caller decides when a prompt is read.
/// </summary>
public sealed partial class PromptLibrary
{
    /// <summary>The manifest file name in the user folder.</summary>
    private const string _ManifestFileName = ".written.json";

    /// <summary>The lock file name in the user folder.</summary>
    private const string _LockFileName = _ManifestFileName + ".lock";

    private const string _Extension = ".md";

    private const int _Eexist = 17; // Linux and macOS.

    private static readonly TimeSpan _lockRetryDelay = TimeSpan.FromMilliseconds(25);

    private static readonly UTF8Encoding _utf8NoBom = new(false);

    /// <param name="userDirectory">The user prompt folder, or null when it is unknown.</param>
    /// <param name="projectDirectory">The project prompt folder, or null when it is unknown.</param>
    public PromptLibrary(string? userDirectory, string? projectDirectory)
    {
        UserDirectory = string.IsNullOrWhiteSpace(userDirectory) ? null : userDirectory;
        ProjectDirectory = string.IsNullOrWhiteSpace(projectDirectory) ? null : projectDirectory;
    }

    /// <summary>The shipped prompts only: no user or project folder is read or written.</summary>
    public static PromptLibrary BuiltIn { get; } = new(null, null);

    public string? UserDirectory { get; }

    public string? ProjectDirectory { get; }

    /// <summary>The manifest path, or null when the user folder is unknown.</summary>
    private string? ManifestPath => UserDirectory is null ? null : Path.Combine(UserDirectory, _ManifestFileName);

    /// <summary>The lock file's path, or null when the user folder is unknown.</summary>
    public string? LockPath => UserDirectory is null ? null : Path.Combine(UserDirectory, _LockFileName);

    /// <summary>How long a writer of the user folder waits for the lock another writer holds.</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The user copy's path for a name (normalized first), or null when the user folder is unknown.</summary>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    private string? UserPath(string name)
    {
        return UserDirectory is null ? null : Path.Combine(UserDirectory, ValidName(name) + _Extension);
    }

    /// <summary>The project copy's path for a name (normalized first), or null when the project folder is unknown.</summary>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    public string? ProjectPath(string name)
    {
        return ProjectDirectory is null ? null : Path.Combine(ProjectDirectory, ValidName(name) + _Extension);
    }

    /// <summary>Whether the project has its own copy of a prompt (normalized first), which overrides the user copy.</summary>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    /// <exception cref="PromptException">The project copy's path may not be inspected (access is denied).</exception>
    public bool HasProjectCopy(string name)
    {
        return ProjectPath(name) is { } path && IsFile(path);
    }

    /// <summary>
    ///     The effective prompt for a name (null or blank means <see cref="PromptVariants.DefaultName" />): the project file,
    ///     else the user file, else the shipped text. An invalid name reads no file and is unknown. A tier whose path may
    ///     not be inspected is an error: no lower tier is used in its place.
    /// </summary>
    /// <exception cref="UnknownPromptException">No tier has the name.</exception>
    /// <exception cref="PromptException">
    ///     A prompt file exists but cannot be read, or a tier's path may not be inspected (access is denied).
    /// </exception>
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

    /// <summary>
    ///     Brings the user copies of the shipped prompts up to date. For each shipped name: a missing copy is written; a copy
    ///     whose bytes equal the shipped text is recorded; a copy that still equals the hash the manifest recorded for it,
    ///     while that hash differs from the shipped text's, is replaced with the shipped text and recorded; anything else is
    ///     an edited copy and is not touched. Files with names that are not shipped are never touched. The manifest is
    ///     written after the prompt files, and only when it changed.
    ///     <para>
    ///         The work is planned without the lock: an up-to-date folder takes no lock, creates no lock file and does not wait.
    ///         Otherwise the manifest and the copies are read again under the lock. A copy that appeared, or was edited, between
    ///         that read and its publication is kept, and recorded only when it equals the shipped text. Never throws.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     One warning line per folder, lock, prompt or manifest that could not be written; the caller labels and prints
    ///     them. When the lock cannot be taken, nothing is written.
    /// </returns>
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

    /// <summary>
    ///     The locked part of <see cref="Seed" />: reads the manifest again, brings each copy up to date and records it, then
    ///     writes the manifest when it changed.
    /// </summary>
    private void SeedUnderLock(List<ShippedCopy> shipped, List<string> warnings)
    {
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

    /// <summary>Writes one copy as <see cref="Plan" /> says, under the lock.</summary>
    /// <returns>Whether the copy holds the shipped text now, so the manifest records it.</returns>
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

        // A copy that appeared or was edited meanwhile is kept; it is recorded only when it equals the shipped text.
        return published || Holds(prompt.Path, prompt.Bytes);
    }

    /// <summary>What <see cref="Seed" /> does with one shipped prompt, from the copy's bytes now and the manifest.</summary>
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

        // Unedited since CodeNinja wrote an older shipped text; anything else is edited.
        return recorded is not null && recorded != shippedHash && recorded == Hash(current) ? SeedStep.Upgrade : SeedStep.Keep;
    }

    /// <summary>
    ///     Every shipped name plus every valid-named <c>*.md</c> file in the user and project folders, in ordinal name order,
    ///     with its effective source and the state of its user copy. A folder that cannot be read is skipped with a warning.
    ///     A path that may not be inspected counts as no file here, and is reported once as a warning.
    /// </summary>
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

    /// <summary>One <see cref="List" /> row: the effective source of a name and the state of its user copy.</summary>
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

    /// <summary>
    ///     Writes the shipped text to the user copy and records it in the manifest, replacing an edited copy. Both writes
    ///     happen under the user folder's lock, with the manifest read inside it.
    /// </summary>
    /// <returns>The user copy's path.</returns>
    /// <exception cref="ArgumentException">The name is invalid or not shipped.</exception>
    /// <exception cref="PromptException">
    ///     The folder cannot be locked (nothing is written then), or the folder, the copy or the manifest cannot be written.
    ///     When only the manifest write fails, the message says that the copy was written; the next <see cref="Seed" />
    ///     records it.
    /// </exception>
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

    /// <summary>
    ///     The user copy's path, creating the copy first when it is missing: from the shipped text, recorded in the manifest,
    ///     when the name is shipped, otherwise empty. A missing copy is created under the user folder's lock and published
    ///     create-only: a file that appeared meanwhile is kept, and recorded only when it equals the shipped text.
    /// </summary>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    /// <exception cref="PromptException">
    ///     The user folder is unknown, the copy's path may not be inspected (access is denied), the folder cannot be locked
    ///     (nothing is written then), or the folder, the copy or the manifest cannot be written. When only the manifest
    ///     write fails, the message says that the copy was written; the next <see cref="Seed" /> records it.
    /// </exception>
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

    /// <summary>
    ///     The project copy's path, creating it and its folder first when it is missing: from the bytes of the effective
    ///     text, or empty when no tier has the name. The copy is published create-only, without a lock: a file that appeared
    ///     meanwhile is kept.
    /// </summary>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    /// <exception cref="PromptException">
    ///     The project folder is unknown, the copy's path may not be inspected (access is denied), the effective text cannot
    ///     be read, or the folder or copy cannot be written.
    /// </exception>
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

    /// <summary>The lowercase SHA-256 hex of <paramref name="bytes" />, as the manifest records it.</summary>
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

    /// <summary>
    ///     Records, under the lock, that the user copy at <paramref name="path" /> holds <paramref name="bytes" />. The
    ///     manifest is read here, so entries another writer added are kept, and written only when it changed.
    /// </summary>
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

    /// <summary>
    ///     Takes the exclusive lock of the user folder's writers (an advisory lock on <see cref="LockPath" />, which conflicts
    ///     between two handles in one process too), retrying until it is free or <see cref="LockTimeout" /> passes. Dispose
    ///     the result to release it; the lock file stays.
    /// </summary>
    /// <exception cref="PromptException">The lock could not be taken in time, or the lock file cannot be created.</exception>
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

    /// <returns>Whether the bytes were published; see <see cref="AtomicWrite" />.</returns>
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

    /// <summary>Valid prompt names of the existing <c>*.md</c> files in a folder; a missing folder has none.</summary>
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

    /// <summary>
    ///     <see cref="IsFile" /> for <see cref="List" />: a path that may not be inspected is no file, and is reported as a
    ///     warning, once per path.
    /// </summary>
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

    /// <summary>
    ///     The manifest entries. A missing, unreadable or corrupt manifest reads as empty, so copies that differ from the
    ///     shipped text count as edited.
    /// </summary>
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
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string?>>(File.ReadAllBytes(path));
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
            JsonSerializer.SerializeToUtf8Bytes(new SortedDictionary<string, string>(entries, StringComparer.Ordinal)),
            Publication.Replace);
    }

    /// <summary>The file's bytes, or null when no file exists at <paramref name="path" />.</summary>
    /// <exception cref="PromptException">The file exists but cannot be read, or the path may not be inspected.</exception>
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

    /// <summary>Whether a readable file at <paramref name="path" /> holds exactly <paramref name="bytes" />.</summary>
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

    /// <summary>
    ///     Whether a file is at <paramref name="path" />, following symbolic links. A missing path, a dangling or looping
    ///     link, a folder and a path through a regular file are no file. Unlike <see cref="File.Exists" />, which is also
    ///     false then, a path that may not be inspected is an error.
    /// </summary>
    /// <exception cref="PromptException">Access to the path, or to the file a link at it points to, is denied.</exception>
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

    /// <summary>
    ///     Writes <paramref name="bytes" /> to a temporary file in the target's folder, then publishes it in one step. A
    ///     symbolic link at <paramref name="path" /> is resolved first, so the file it points to is written and the link
    ///     survives. An existing target's Unix permissions carry over when it is replaced. The temporary file never stays.
    /// </summary>
    /// <param name="expected">For <see cref="Publication.ReplaceIfUnchanged" />, the bytes the target was read as.</param>
    /// <returns>
    ///     Whether the bytes were published. False when the target was kept: a file appeared at a
    ///     <see cref="Publication.CreateOnly" /> target, or a <see cref="Publication.ReplaceIfUnchanged" /> target no longer
    ///     holds <paramref name="expected" />.
    /// </returns>
    private bool AtomicWrite(string path, byte[] bytes, Publication publication, byte[]? expected = null)
    {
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

    /// <summary>
    ///     Publishes the finished temporary file at <paramref name="target" /> without ever overwriting: a hard link fails
    ///     when anything has the name, and the content is complete from the first instant. Where hard links are unavailable
    ///     (the file system, Windows, a missing entry point), <see cref="File.Move(string, string, bool)" /> without
    ///     overwrite stands in.
    /// </summary>
    /// <returns>False when a file appeared at the target, which is kept.</returns>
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

    /// <summary>The hard-link step of <see cref="PublishNew" />.</summary>
    /// <returns>
    ///     True when the link was made; false when a file already has the target's name, which is kept; null when hard
    ///     links are unavailable or the link failed otherwise, so a move stands in.
    /// </returns>
    /// <exception cref="IOException">A folder has the target's name.</exception>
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

    /// <summary>Whether the upgrade's target still holds the bytes it was read as; a target that is gone does not.</summary>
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

    /// <summary>A shipped prompt: its name, its user copy's path and the bytes of its shipped text.</summary>
    private sealed record ShippedCopy(string Name, string Path, byte[] Bytes);

    private enum SeedStep
    {
        Keep,
        Create,
        Upgrade,
        Record
    }

    /// <summary>How <see cref="AtomicWrite" /> puts its temporary file in place.</summary>
    private enum Publication
    {
        /// <summary>Renames over the target (<see cref="Reset" />, the manifest).</summary>
        Replace,

        /// <summary>Creates the target and never overwrites one (a missing copy).</summary>
        CreateOnly,

        /// <summary>Renames over the target only while it still holds the bytes that were read (an upgrade).</summary>
        ReplaceIfUnchanged
    }
}

/// <summary>
///     A prompt that cannot be read or written, or a prompt folder that cannot be locked; the message names the path and the
///     reason.
/// </summary>
public class PromptException : Exception
{
    public PromptException(string message) : base(message)
    {
    }

    public PromptException(string message, Exception? innerException) : base(message, innerException)
    {
    }
}

/// <summary>
///     A prompt name that resolves in no tier (an invalid name is always unknown):
///     <c>
///         Unknown prompt variant '&lt;name&gt;': no &lt;name&gt;.md in &lt;project folder&gt; or &lt;user folder&gt;, and no shipped
///         prompt of that name (shipped: claude, deepseek, default, glm, kimi, openai, qwen)
///     </c>
///     . Only the known folders are listed.
/// </summary>
public sealed class UnknownPromptException : PromptException
{
    public UnknownPromptException(string name, string? projectDirectory, string? userDirectory)
        : base(BuildMessage(name, projectDirectory, userDirectory))
    {
        Name = name;
    }

    /// <summary>The normalized name.</summary>
    public string Name { get; }

    private static string BuildMessage(string name, string? projectDirectory, string? userDirectory)
    {
        var folders = new[] { projectDirectory, userDirectory }.OfType<string>().ToArray();
        var where = folders.Length == 0 ? string.Empty : $"no {name}.md in {string.Join(" or ", folders)}, and ";

        return $"Unknown prompt variant '{name}': {where}no shipped prompt of that name (shipped: {string.Join(", ", PromptVariants.ShippedNames)})";
    }
}