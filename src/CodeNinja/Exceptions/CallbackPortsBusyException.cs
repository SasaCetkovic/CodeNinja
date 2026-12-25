namespace CodeNinja.Exceptions;

public sealed class CallbackPortsBusyException(IReadOnlyList<int> ports, Exception? inner = null)
    : Exception($"ports {string.Join(" and ", ports)} on 127.0.0.1 are in use", inner)
{
    public IReadOnlyList<int> Ports { get; } = ports;
}
