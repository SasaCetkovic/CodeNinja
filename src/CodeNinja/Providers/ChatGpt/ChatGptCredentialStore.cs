using System.Globalization;
using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Providers.ChatGpt;

/// <summary>What <see cref="ChatGptCredentialStore.Load" /> found: credentials, or none with an optional warning.</summary>
public sealed record ChatGptStoreLoad(ChatGptCredentials? Credentials, string? Warning)
{
    public override string ToString()
    {
        return $"ChatGptStoreLoad {{ Credentials = {Credentials?.ToString() ?? "null"}, Warning = {Warning} }}";
    }
}

/// <summary>
///     A credentials file that cannot be written or deleted, or a lock that cannot be taken; the message names the path and
///     the reason. <see cref="LockBusy" /> marks a lock another process held for the whole wait.
/// </summary>
public sealed class ChatGptStoreException(string message, Exception? inner = null, bool lockBusy = false)
    : Exception(message, inner)
{
    public bool LockBusy { get; } = lockBusy;
}

/// <summary>
///     CodeNinja's own ChatGPT credentials file, <c>$XDG_STATE_HOME/codeninja/auth.json</c> (see
///     <see cref="AuthPaths.CodeNinjaAuthFile" />):
///     <c>
///         {"chatgpt":{"idToken","accessToken","refreshToken","accountId",
///         "expiresAt","lastRefresh"}}
///     </c>
///     , UTF-8 without a BOM, times in ISO 8601 UTC. Each write goes to a temp file created
///     with mode 0600 in the same folder and then replaces the file in one rename. A missing state folder is created with
///     mode 0700; an existing folder's mode is never changed. A sibling <c>auth.json.lock</c> serializes refreshes across
///     processes.
/// </summary>
public sealed class ChatGptCredentialStore
{
    private const UnixFileMode _FileMode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode _FolderMode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private static readonly TimeSpan _lockRetryDelay = TimeSpan.FromMilliseconds(25);

    private readonly TimeProvider _time;

    /// <param name="path">The credentials file.</param>
    /// <param name="time">The clock the lock wait is measured on; <see cref="TimeProvider.System" /> by default.</param>
    public ChatGptCredentialStore(string path, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FilePath = Path.GetFullPath(path);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The credentials file.</summary>
    public string FilePath { get; }

    /// <summary>The sibling lock file, <c>auth.json.lock</c>.</summary>
    public string LockPath => FilePath + ".lock";

    /// <summary>Whether the credentials file exists (it may still be unreadable or corrupt).</summary>
    public bool Exists => File.Exists(FilePath);

    /// <summary>
    ///     Reads the file. A missing file, or one without a <c>chatgpt</c> entry, is no sign-in. A file that cannot be read
    ///     or is corrupt is no sign-in plus a one-line <c>warning:</c> naming it; it is left in place.
    /// </summary>
    public ChatGptStoreLoad Load()
    {
        byte[] bytes;
        try
        {
            if (!File.Exists(FilePath))
            {
                return new ChatGptStoreLoad(null, null);
            }

            bytes = File.ReadAllBytes(FilePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ChatGptStoreLoad(null, null);
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            return new ChatGptStoreLoad(null, Warning($"cannot read it ({ex.Message})"));
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ChatGptStoreLoad(null, Warning("it is not a JSON object"));
            }

            if (!document.RootElement.TryGetProperty("chatgpt", out var entry) || entry.ValueKind == JsonValueKind.Null)
            {
                return new ChatGptStoreLoad(null, null);
            }

            return Parse(entry) is { } credentials
                ? new ChatGptStoreLoad(credentials, null)
                : new ChatGptStoreLoad(null, Warning("its chatgpt entry is incomplete or malformed"));
        }
        catch (JsonException)
        {
            return new ChatGptStoreLoad(null, Warning("it is not valid JSON"));
        }
    }

    /// <summary>Replaces the file with <paramref name="credentials" /> (mode 0600).</summary>
    /// <exception cref="ChatGptStoreException">The folder or the file cannot be written.</exception>
    public void Save(ChatGptCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var bytes = Serialize(credentials);
        var directory = Path.GetDirectoryName(FilePath)!;
        var temp = Path.Combine(directory, $".{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            EnsureDirectory(directory);
            using (var stream = new FileStream(temp, PrivateFileOptions(FileMode.CreateNew, FileAccess.Write)))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            TryDelete(temp);

            throw new ChatGptStoreException($"cannot write {FilePath}: {ex.Message}", ex);
        }
    }

    /// <summary>Deletes the file and its lock file; returns whether the credentials file existed.</summary>
    /// <exception cref="ChatGptStoreException">The file exists but cannot be deleted.</exception>
    public bool Delete()
    {
        bool existed;
        try
        {
            existed = File.Exists(FilePath);
            if (existed)
            {
                File.Delete(FilePath);
            }
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            throw new ChatGptStoreException($"cannot delete {FilePath}: {ex.Message}", ex);
        }

        TryDelete(LockPath);

        return existed;
    }

    /// <summary>
    ///     Takes the exclusive refresh lock (an advisory lock on <c>auth.json.lock</c>, created with mode 0600), retrying
    ///     until it is free, <paramref name="timeout" /> passes or the token is canceled. Dispose the result to release it.
    /// </summary>
    /// <exception cref="ChatGptStoreException">The lock could not be taken in time, or the lock file cannot be created.</exception>
    public async Task<IDisposable> AcquireLockAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = _time.GetUtcNow() + timeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                EnsureDirectory(Path.GetDirectoryName(FilePath)!);

                return new FileStream(LockPath, PrivateFileOptions(FileMode.OpenOrCreate, FileAccess.ReadWrite));
            }
            catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException
                                             and not PathTooLongException)
            {
                // Another process (or another sign-in in this one) holds the lock.
                if (_time.GetUtcNow() >= deadline)
                {
                    throw new ChatGptStoreException($"cannot lock {LockPath}: another CodeNinja process holds it", ex, lockBusy: true);
                }
            }
            catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
            {
                throw new ChatGptStoreException($"cannot lock {LockPath}: {ex.Message}", ex);
            }

            await Task.Delay(_lockRetryDelay, _time, cancellationToken);
        }
    }

    /// <summary>Options for a file only its owner may read or write (mode 0600 where the OS has modes), opened unshared.</summary>
    private static FileStreamOptions PrivateFileOptions(FileMode mode, FileAccess access)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = access,
            Share = FileShare.None
        };

        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = _FileMode0600;
        }

        return options;
    }

    private string Warning(string reason)
    {
        return $"warning: ignoring the ChatGPT sign-in in {FilePath}: {reason}";
    }

    private static ChatGptCredentials? Parse(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var accessToken = ChatGptJwt.NonBlankString(entry, "accessToken");
        var refreshToken = ChatGptJwt.NonBlankString(entry, "refreshToken");

        if (accessToken is null || refreshToken is null)
        {
            return null;
        }

        if (!TryReadOptionalString(entry, "idToken", out var idToken)
            || !TryReadOptionalString(entry, "accountId", out var accountId)
            || !TryReadTime(entry, "expiresAt", out var expiresAt)
            || !TryReadTime(entry, "lastRefresh", out var lastRefresh))
        {
            return null;
        }

        return new ChatGptCredentials(
            idToken ?? string.Empty,
            accessToken,
            refreshToken,
            string.IsNullOrWhiteSpace(accountId) ? null : accountId,
            expiresAt,
            lastRefresh);
    }

    private static bool TryReadOptionalString(JsonElement entry, string name, out string? value)
    {
        value = null;

        if (!entry.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString();

        return true;
    }

    private static bool TryReadTime(JsonElement entry, string name, out DateTimeOffset? value)
    {
        value = null;

        if (!entry.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (!DateTimeOffset.TryParse(element.GetString(), CultureInfo.InvariantCulture, styles, out var parsed))
        {
            return false;
        }

        value = parsed.ToUniversalTime();

        return true;
    }

    private static byte[] Serialize(ChatGptCredentials credentials)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("chatgpt");
            writer.WriteString("idToken", credentials.IdToken);
            writer.WriteString("accessToken", credentials.AccessToken);
            writer.WriteString("refreshToken", credentials.RefreshToken);
            WriteNullable(writer, "accountId", credentials.AccountId);
            WriteNullable(writer, "expiresAt", credentials.ExpiresAt is null ? null : ChatGptCredentials.Format(credentials.ExpiresAt));
            WriteNullable(writer, "lastRefresh", credentials.LastRefresh is null ? null : ChatGptCredentials.Format(credentials.LastRefresh));
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        buffer.WriteByte((byte)'\n');

        return buffer.ToArray();
    }

    private static void WriteNullable(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    /// <summary>
    ///     Creates each missing folder of <paramref name="directory" />, outermost first, with mode 0700 (the XDG rule for
    ///     state folders); existing folders are left as they are.
    /// </summary>
    private static void EnsureDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);

            return;
        }

        var missing = new Stack<string>();
        for (var current = Path.GetFullPath(directory);
             current is not null && !Directory.Exists(current);
             current = Path.GetDirectoryName(current))
        {
            missing.Push(current);
        }

        // Directory.CreateDirectory(path, mode) gives only the last folder the mode, so each is created on its own.
        while (missing.TryPop(out var folder))
        {
            Directory.CreateDirectory(folder, _FolderMode0700);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
        }
    }
}
