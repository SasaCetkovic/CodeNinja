namespace CodeNinja.Cli;

// Callers can redirect Console streams after construction, so don't cache them.
internal sealed class ConsoleStreams : IStandardStreams
{
    public TextReader In => Console.In;

    public TextWriter Out => Console.Out;

    public TextWriter Error => Console.Error;

    public bool IsInputRedirected => Console.IsInputRedirected;

    public bool IsOutputRedirected => Console.IsOutputRedirected;

    public bool IsErrorRedirected => Console.IsErrorRedirected;

    public Stream OpenStandardInput() => Console.OpenStandardInput();

    public Stream OpenStandardOutput()
    {
        return Console.OpenStandardOutput();
    }
}
