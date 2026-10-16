namespace CodeNinja.Cli;

/// <summary>
///     The console's standard streams, read from <see cref="Console" /> at each use, so a caller that redirects
///     <see cref="Console.In" />, <see cref="Console.Out" /> or <see cref="Console.Error" /> is followed.
/// </summary>
internal sealed class ConsoleStreams : IStandardStreams
{
    public TextReader In => Console.In;

    public TextWriter Out => Console.Out;

    public TextWriter Error => Console.Error;

    public bool IsInputRedirected => Console.IsInputRedirected;

    public bool IsOutputRedirected => Console.IsOutputRedirected;

    public Stream OpenStandardOutput()
    {
        return Console.OpenStandardOutput();
    }
}
