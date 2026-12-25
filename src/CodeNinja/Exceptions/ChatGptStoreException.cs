namespace CodeNinja.Exceptions;

public sealed class ChatGptStoreException(string message, Exception? inner = null, bool lockBusy = false)
    : Exception(message, inner)
{
    public bool LockBusy { get; } = lockBusy;
}
