namespace CodeNinja.Cli;

/// <summary>One live output writer for a physical checkout, even across rooms and across processes sharing the project store.</summary>
internal sealed class VerifyLane
{
    private static readonly Lock _checkoutsGate = new();
    private static readonly Dictionary<string, Checkout> _checkouts = new(StringComparer.Ordinal);
    internal const string LockFile = "verify.lock";
    internal const string DirtyFile = "verify.dirty";
    private const string _unsafe = "Verification output lane is unsafe. Confirm all build/test processes have stopped and clean their outputs before removing verify.dirty from the project state directory.";

    private readonly string _requestedRoot;
    private readonly string _requestedFolder;
    private readonly string _root;
    private readonly string _folder;

    internal VerifyLane(string root, string sessionFolder)
    {
        _requestedRoot = Path.GetFullPath(root);
        _requestedFolder = Path.GetFullPath(sessionFolder);
        _root = ProjectTrust.Canonical(_requestedRoot);
        _folder = ProjectTrust.Canonical(_requestedFolder, _root);
    }

    internal async Task<Lease> AcquireAsync(TimeProvider clock, CancellationToken cancellationToken)
    {
        var checkout = Rent(_root);
        var entered = false;
        try
        {
            await checkout.Gate.WaitAsync(cancellationToken);
            entered = true;
            CheckStore(checkout);
            var delayMs = 25;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryOpen(Path.Combine(_folder, LockFile)) is { } stream)
                {
                    var marker = Path.Combine(_folder, DirtyFile);
                    try
                    {
                        if (TurnNode.Inspect(marker) is not null) throw new LaneException(_unsafe);
                        return new Lease(_root, checkout, stream, marker);
                    }
                    catch
                    {
                        stream.Dispose();
                        throw;
                    }
                }

                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), clock, cancellationToken);
                delayMs = Math.Min(250, delayMs * 2);
            }
        }
        catch
        {
            if (entered) checkout.Gate.Release();
            Return(_root, checkout);
            throw;
        }
    }

    private static Checkout Rent(string root)
    {
        lock (_checkoutsGate)
        {
            if (!_checkouts.TryGetValue(root, out var checkout)) _checkouts[root] = checkout = new Checkout();
            checkout.Users++;
            return checkout;
        }
    }

    private static void Return(string root, Checkout checkout)
    {
        lock (_checkoutsGate)
        {
            if (--checkout.Users == 0 && checkout.DirtyMarker is null) _checkouts.Remove(root);
        }
    }

    private void CheckStore(Checkout checkout)
    {
        if (ProjectTrust.Canonical(_requestedRoot) != _root || ProjectTrust.Canonical(_requestedFolder, _root) != _folder)
            throw new LaneException("Verification checkout or project state directory changed.");
        if (checkout.DirtyMarker is { } previous)
        {
            // A second state directory in this process must not bypass an unsafe lane. Clearing
            // the marker after confirming cleanup is an operator action, not an automatic recovery.
            if (TurnNode.Inspect(previous) is not null) throw new LaneException(_unsafe);
            checkout.DirtyMarker = null;
        }

        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_folder);
        else Directory.CreateDirectory(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (TurnNode.Inspect(_folder) is not { Directory: true }) throw new LaneException("Unsafe verification project state directory.");
    }

    private static FileStream? TryOpen(string path)
    {
        if (TurnNode.Inspect(path) is { Regular: false }) throw new LaneException("Unsafe verification lock file.");
        try
        {
            // Never unlink the lock: a later open must contend on the same filesystem object.
            return new FileStream(path, Options(FileMode.OpenOrCreate));
        }
        catch (IOException ex) when (IsSharingContention(ex))
        {
            return null;
        }
    }

    private static bool IsSharingContention(IOException ex) => OperatingSystem.IsWindows()
        ? ex.HResult == unchecked((int)0x80070020) // ERROR_SHARING_VIOLATION
        : ex.HResult == (OperatingSystem.IsMacOS() ? 35 : 11); // flock: EWOULDBLOCK

    private static FileStreamOptions Options(FileMode mode)
    {
        var options = new FileStreamOptions { Access = FileAccess.ReadWrite, Mode = mode, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    internal sealed class LaneException(string message) : IOException(message);

    internal sealed class Checkout
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal string? DirtyMarker { get; set; }
        internal int Users { get; set; }
    }

    internal sealed class Lease(string root, Checkout checkout, FileStream stream, string marker) : IDisposable
    {
        private int _disposed;

        // If this process dies or abandons a group, the OS releases the lock but this marker stays.
        internal void MarkDirty()
        {
            using var file = new FileStream(marker, Options(FileMode.CreateNew));
            checkout.DirtyMarker = marker;
            file.Flush(flushToDisk: true);
        }

        internal void MarkClean()
        {
            File.Delete(marker);
            checkout.DirtyMarker = null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { stream.Dispose(); }
            finally
            {
                checkout.Gate.Release();
                Return(root, checkout);
            }
        }
    }
}
