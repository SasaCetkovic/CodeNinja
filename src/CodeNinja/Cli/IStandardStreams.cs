namespace CodeNinja.Cli;

// Tests substitute these streams to script stdin and capture raw stdout.
internal interface IStandardStreams
{
    TextReader In { get; }

    TextWriter Out { get; }

    TextWriter Error { get; }

    bool IsInputRedirected { get; }

    bool IsOutputRedirected { get; }

    bool IsErrorRedirected => true;

    // ACP frames UTF-8 bytes independently of console encoding. The caller disposes both streams.
    Stream OpenStandardInput();

    // Preserve `prompt show` bytes and encode redirected JSONL and ACP independently of the console. The caller disposes it.
    Stream OpenStandardOutput();
}
