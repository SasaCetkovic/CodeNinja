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
/// The state of a prompt's user copy: missing; unedited (its bytes equal the shipped text); edited; edited while the
/// shipped default has changed since CodeNinja last wrote the copy; or added (a user file whose name is not shipped).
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
/// An effective prompt: its normalized name, its text (UTF-8, a leading BOM dropped), the exact bytes it was read from
/// (the UTF-8 encoding of the shipped text for <see cref="PromptSource.BuiltIn"/>), its source and its file path
/// (null for <see cref="PromptSource.BuiltIn"/>).
/// </summary>
public sealed record ResolvedPrompt(string Name, string Text, byte[] Bytes, PromptSource Source, string? Path);

/// <summary>One <c>codeninja prompt list</c> row.</summary>
public sealed record PromptListEntry(string Name, PromptSource Source, UserCopyState UserCopy);

/// <summary>The <c>codeninja prompt list</c> rows in ordinal name order, and the warnings for folders or files it could not read.</summary>
public sealed record PromptListing(IReadOnlyList<PromptListEntry> Entries, IReadOnlyList<string> Warnings);

/// <summary>
/// The system-prompt variants in three tiers (FR23, FR24): the project's <c>.codeninja/prompts/&lt;name&gt;.md</c>, then the
/// user copy <c>&lt;user folder&gt;/&lt;name&gt;.md</c>, then the shipped text (<see cref="PromptVariants"/>). Either folder
/// may be unknown (null); <see cref="BuiltIn"/> knows neither and so resolves the shipped text only.
/// <para>
/// <see cref="Seed"/> writes missing user copies from the shipped text and records what it wrote in
/// <c>&lt;user folder&gt;/.written.json</c> (<c>{"&lt;name&gt;":"&lt;lowercase SHA-256 hex of the bytes written&gt;"}</c>), so an
/// unedited copy follows a changed shipped text and an edited one is kept. Every write goes to a temporary file in the
/// target's folder that then atomically replaces the target; a symbolic link is written through, so it survives. Writes
/// are UTF-8 without a BOM.
/// </para>
/// Files are read on every call: nothing is cached, so the caller decides when a prompt is read.
/// </summary>
public sealed class PromptLibrary
{
    /// <summary>The manifest file name in the user folder.</summary>
    public const string ManifestFileName = ".written.json";

    private const string Extension = ".md";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The shipped prompts only: no user or project folder is read or written.</summary>
    public static PromptLibrary BuiltIn { get; } = new(null, null);

    /// <param name="userDirectory">The user prompt folder, or null when it is unknown.</param>
    /// <param name="projectDirectory">The project prompt folder, or null when it is unknown.</param>
    public PromptLibrary(string? userDirectory, string? projectDirectory)
    {
        UserDirectory = string.IsNullOrWhiteSpace(userDirectory) ? null : userDirectory;
        ProjectDirectory = string.IsNullOrWhiteSpace(projectDirectory) ? null : projectDirectory;
    }

    public string? UserDirectory { get; }

    public string? ProjectDirectory { get; }

    /// <summary>The manifest path, or null when the user folder is unknown.</summary>
    public string? ManifestPath => UserDirectory is null ? null : Path.Combine(UserDirectory, ManifestFileName);

    /// <summary>The user copy's path for a name (normalized first), or null when the user folder is unknown.</summary>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    public string? UserPath(string name) => UserDirectory is null ? null : Path.Combine(UserDirectory, ValidName(name) + Extension);

    /// <summary>The project copy's path for a name (normalized first), or null when the project folder is unknown.</summary>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    public string? ProjectPath(string name) => ProjectDirectory is null ? null : Path.Combine(ProjectDirectory, ValidName(name) + Extension);

    /// <summary>Whether the project has its own copy of a prompt (normalized first), which overrides the user copy.</summary>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    public bool HasProjectCopy(string name) => ProjectPath(name) is { } path && IsFile(path);

    /// <summary>
    /// The effective prompt for a name (null or blank means <see cref="PromptVariants.DefaultName"/>): the project file,
    /// else the user file, else the shipped text. An invalid name reads no file and is unknown.
    /// </summary>
    /// <exception cref="UnknownPromptException">No tier has the name.</exception>
    /// <exception cref="PromptException">A prompt file exists but cannot be read.</exception>
    public ResolvedPrompt Resolve(string? name)
    {
        string normalized = PromptVariants.Normalize(name);
        if (PromptVariants.IsValidName(normalized))
        {
            foreach (var (directory, source) in new[] { (ProjectDirectory, PromptSource.Project), (UserDirectory, PromptSource.User) })
            {
                if (directory is null) continue;
                string path = Path.Combine(directory, normalized + Extension);
                byte[]? bytes = ReadIfExists(path);
                if (bytes is not null)
                {
                    return new ResolvedPrompt(normalized, Decode(bytes), bytes, source, path);
                }
            }

            if (PromptVariants.TryGetShipped(normalized, out string? shipped))
            {
                return new ResolvedPrompt(normalized, shipped, Utf8NoBom.GetBytes(shipped), PromptSource.BuiltIn, null);
            }
        }

        throw new UnknownPromptException(normalized, ProjectDirectory, UserDirectory);
    }

    /// <summary>
    /// Brings the user copies of the shipped prompts up to date. For each shipped name: a missing copy is written; a copy
    /// whose bytes equal the shipped text is recorded; a copy that still equals the hash the manifest recorded for it,
    /// while that hash differs from the shipped text's, is replaced with the shipped text and recorded; anything else is
    /// an edited copy and is not touched. Files with names that are not shipped are never touched. The manifest is
    /// written after the prompt files, and only when it changed.
    /// </summary>
    /// <returns>One warning line per folder, prompt or manifest that could not be written; the caller labels and prints them.</returns>
    public IReadOnlyList<string> Seed()
    {
        var warnings = new List<string>();
        if (UserDirectory is null) return warnings;

        try
        {
            Directory.CreateDirectory(UserDirectory);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            warnings.Add($"warning: cannot write prompt folder '{UserDirectory}': {ex.Message}; using the built-in prompts");
            return warnings;
        }

        var manifest = ReadManifest();
        bool changed = false;
        foreach (string name in PromptVariants.ShippedNames)
        {
            PromptVariants.TryGetShipped(name, out string? text);
            byte[] shipped = Utf8NoBom.GetBytes(text!);
            string shippedHash = Hash(shipped);
            string path = Path.Combine(UserDirectory, name + Extension);

            byte[]? current;
            try
            {
                current = ReadIfExists(path);
            }
            catch (PromptException)
            {
                continue; // It cannot be compared, so it counts as edited.
            }

            // Missing, or unedited since CodeNinja wrote an older shipped text.
            bool write = current is null
                || (manifest.TryGetValue(name, out string? recorded) && recorded != shippedHash && recorded == Hash(current));
            if (write)
            {
                try
                {
                    AtomicWrite(path, shipped);
                }
                catch (Exception ex) when (IsFileSystemFailure(ex))
                {
                    warnings.Add($"warning: cannot write prompt '{path}': {ex.Message}");
                    continue;
                }
            }
            else if (!current!.AsSpan().SequenceEqual(shipped))
            {
                continue; // Edited.
            }

            if (!manifest.TryGetValue(name, out string? previous) || previous != shippedHash)
            {
                manifest[name] = shippedHash;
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
                warnings.Add($"warning: cannot write prompt manifest '{ManifestPath}': {ex.Message}");
            }
        }

        return warnings;
    }

    /// <summary>
    /// Every shipped name plus every valid-named <c>*.md</c> file in the user and project folders, in ordinal name order,
    /// with its effective source and the state of its user copy. A folder that cannot be read is skipped with a warning.
    /// </summary>
    public PromptListing List()
    {
        var warnings = new List<string>();
        var names = new SortedSet<string>(PromptVariants.ShippedNames, StringComparer.Ordinal);
        names.UnionWith(FileNames(UserDirectory, warnings));
        names.UnionWith(FileNames(ProjectDirectory, warnings));

        var manifest = ReadManifest();
        var entries = new List<PromptListEntry>(names.Count);
        foreach (string name in names)
        {
            string? projectPath = ProjectDirectory is null ? null : Path.Combine(ProjectDirectory, name + Extension);
            string? userPath = UserDirectory is null ? null : Path.Combine(UserDirectory, name + Extension);
            bool hasUser = userPath is not null && IsFile(userPath);
            PromptSource source = projectPath is not null && IsFile(projectPath) ? PromptSource.Project
                : hasUser ? PromptSource.User
                : PromptSource.BuiltIn;
            entries.Add(new PromptListEntry(name, source, UserCopy(name, hasUser ? userPath : null, manifest, warnings)));
        }

        return new PromptListing(entries, warnings);
    }

    /// <summary>
    /// Writes the shipped text to the user copy and records it in the manifest, replacing an edited copy.
    /// </summary>
    /// <returns>The user copy's path.</returns>
    /// <exception cref="ArgumentException">The name is invalid or not shipped.</exception>
    /// <exception cref="PromptException">The folder, the copy or the manifest cannot be written.</exception>
    public string Reset(string name)
    {
        string normalized = ValidName(name);
        if (!PromptVariants.TryGetShipped(normalized, out string? text))
        {
            throw new ArgumentException($"'{normalized}' is not a shipped prompt.", nameof(name));
        }

        string path = RequireUserPath(normalized);
        WriteUserCopy(path, normalized, Utf8NoBom.GetBytes(text));
        return path;
    }

    /// <summary>
    /// The user copy's path, creating the copy first when it is missing: from the shipped text, recorded in the manifest,
    /// when the name is shipped, otherwise empty.
    /// </summary>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    /// <exception cref="PromptException">The user folder is unknown, or the folder, the copy or the manifest cannot be written.</exception>
    public string EnsureUserCopy(string name)
    {
        string normalized = ValidName(name);
        string path = RequireUserPath(normalized);
        if (IsFile(path)) return path;

        if (PromptVariants.TryGetShipped(normalized, out string? text))
        {
            WriteUserCopy(path, normalized, Utf8NoBom.GetBytes(text));
        }
        else
        {
            CreateFolder(UserDirectory!);
            WritePrompt(path, []);
        }
        return path;
    }

    /// <summary>
    /// The project copy's path, creating it and its folder first when it is missing: from the bytes of the effective
    /// text, or empty when no tier has the name.
    /// </summary>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    /// <exception cref="PromptException">The project folder is unknown, the effective text cannot be read, or the folder or copy cannot be written.</exception>
    public string EnsureProjectCopy(string name)
    {
        string normalized = ValidName(name);
        string path = ProjectPath(normalized) ?? throw new PromptException("cannot create a project prompt: the project folder is unknown");
        if (IsFile(path)) return path;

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
        WritePrompt(path, bytes);
        return path;
    }

    /// <summary>The lowercase SHA-256 hex of <paramref name="bytes"/>, as the manifest records it.</summary>
    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string ValidName(string name)
    {
        string normalized = PromptVariants.Normalize(name);
        return PromptVariants.IsValidName(normalized)
            ? normalized
            : throw new ArgumentException($"Invalid prompt name '{normalized}'.", nameof(name));
    }

    private string RequireUserPath(string normalized) =>
        UserPath(normalized) ?? throw new PromptException("cannot write a user prompt: the user prompt folder is unknown");

    private void WriteUserCopy(string path, string name, byte[] bytes)
    {
        CreateFolder(UserDirectory!);
        WritePrompt(path, bytes);

        var manifest = ReadManifest();
        manifest[name] = Hash(bytes);
        try
        {
            WriteManifest(manifest);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            throw new PromptException($"cannot write prompt manifest '{ManifestPath}': {ex.Message}", ex);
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

    private static void WritePrompt(string path, byte[] bytes)
    {
        try
        {
            AtomicWrite(path, bytes);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            throw new PromptException($"cannot write prompt '{path}': {ex.Message}", ex);
        }
    }

    private UserCopyState UserCopy(string name, string? userPath, Dictionary<string, string> manifest, List<string> warnings)
    {
        if (userPath is null) return UserCopyState.Missing;
        if (!PromptVariants.TryGetShipped(name, out string? text)) return UserCopyState.Added;

        byte[] shipped = Utf8NoBom.GetBytes(text);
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

        if (current is not null && current.AsSpan().SequenceEqual(shipped)) return UserCopyState.Unedited;
        return manifest.TryGetValue(name, out string? recorded) && recorded != Hash(shipped)
            ? UserCopyState.EditedDefaultChanged
            : UserCopyState.Edited;
    }

    /// <summary>Valid prompt names of the existing <c>*.md</c> files in a folder; a missing folder has none.</summary>
    private static IEnumerable<string> FileNames(string? directory, List<string> warnings)
    {
        if (directory is null || !Directory.Exists(directory)) return [];
        try
        {
            return Directory.EnumerateFiles(directory, "*" + Extension)
                .Select(Path.GetFileName)
                .Where(file => file!.EndsWith(Extension, StringComparison.Ordinal))
                .Select(file => file![..^Extension.Length])
                .Where(PromptVariants.IsValidName)
                .Where(name => IsFile(Path.Combine(directory, name + Extension)))
                .ToList();
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            warnings.Add($"warning: cannot read prompt folder '{directory}': {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// The manifest entries. A missing, unreadable or corrupt manifest reads as empty, so copies that differ from the
    /// shipped text count as edited.
    /// </summary>
    private Dictionary<string, string> ReadManifest()
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        string? path = ManifestPath;
        if (path is null || !File.Exists(path)) return entries;
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string?>>(File.ReadAllBytes(path));
            foreach (var (name, hash) in parsed ?? [])
            {
                if (hash is not null) entries[name] = hash;
            }
            return entries;
        }
        catch (Exception ex) when (ex is JsonException || IsFileSystemFailure(ex))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private void WriteManifest(Dictionary<string, string> entries) =>
        AtomicWrite(ManifestPath!, JsonSerializer.SerializeToUtf8Bytes(new SortedDictionary<string, string>(entries, StringComparer.Ordinal)));

    /// <summary>The file's bytes, or null when no file exists at <paramref name="path"/>.</summary>
    /// <exception cref="PromptException">The file exists but cannot be read.</exception>
    private static byte[]? ReadIfExists(string path)
    {
        if (!IsFile(path)) return null;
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

    private static string Decode(byte[] bytes)
    {
        ReadOnlySpan<byte> span = bytes;
        ReadOnlySpan<byte> bom = [0xEF, 0xBB, 0xBF];
        if (span.StartsWith(bom)) span = span[bom.Length..];
        return Utf8NoBom.GetString(span);
    }

    /// <summary>
    /// Whether a file exists at <paramref name="path"/>, following symbolic links: unlike <see cref="File.Exists"/>, a
    /// dangling link is no file.
    /// </summary>
    private static bool IsFile(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true) is not { } target || target.Exists;
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> to a temporary file in the target's folder, then renames it over the target. A
    /// symbolic link at <paramref name="path"/> is resolved first, so the file it points to is replaced and the link
    /// survives. An existing target's Unix permissions carry over.
    /// </summary>
    private static void AtomicWrite(string path, byte[] bytes)
    {
        string target = ResolveLink(path);
        string directory = Path.GetDirectoryName(Path.GetFullPath(target))!;
        string temp = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows() && File.Exists(target))
            {
                try { File.SetUnixFileMode(temp, File.GetUnixFileMode(target)); }
                catch (Exception ex) when (IsFileSystemFailure(ex)) { }
            }
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (IsFileSystemFailure(ex)) { }
            throw;
        }
    }

    private static string ResolveLink(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is null) return path;
        return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
    }

    private static bool IsFileSystemFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException;
}

/// <summary>A prompt that cannot be read or written; the message names the path and the reason.</summary>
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
/// A prompt name that resolves in no tier (an invalid name is always unknown):
/// <c>Unknown prompt variant '&lt;name&gt;': no &lt;name&gt;.md in &lt;project folder&gt; or &lt;user folder&gt;, and no shipped
/// prompt of that name (shipped: deepseek, glm, kimi, openai, qwen)</c>. Only the known folders are listed.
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
        string[] folders = new[] { projectDirectory, userDirectory }.OfType<string>().ToArray();
        string where = folders.Length == 0 ? string.Empty : $"no {name}.md in {string.Join(" or ", folders)}, and ";
        return $"Unknown prompt variant '{name}': {where}no shipped prompt of that name (shipped: {string.Join(", ", PromptVariants.ShippedNames)})";
    }
}
