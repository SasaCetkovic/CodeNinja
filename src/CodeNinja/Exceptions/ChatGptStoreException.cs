namespace CodeNinja.Exceptions;

/// <summary>
///     A credentials file that cannot be written or deleted, or a lock that cannot be taken; the message names the path and
///     the reason. <see cref="LockBusy" /> marks a lock another process held for the whole wait.
/// </summary>
public sealed class ChatGptStoreException(string message, Exception? inner = null, bool lockBusy = false)
    : Exception(message, inner)
{
    public bool LockBusy { get; } = lockBusy;
}
