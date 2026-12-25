namespace CodeNinja.Cli;

// Tests substitute these streams to script stdin and capture raw stdout.
internal interface IStandardStreams
{
    TextReader In { get; }

    TextWriter Out { get; }

    TextWriter Error { get; }

    bool IsInputRedirected { get; }

    bool IsOutputRedirected { get; }

    // `prompt show` needs the raw stream to preserve the original bytes. The caller disposes it.
    Stream OpenStandardOutput();
}
