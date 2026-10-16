namespace CodeNinja.Cli;

/// <summary>
///     The process's standard streams as the commands use them. <see cref="ConsoleStreams" /> is the console; tests replace
///     it to script stdin or to capture the raw standard output.
/// </summary>
internal interface IStandardStreams
{
    TextReader In { get; }

    TextWriter Out { get; }

    TextWriter Error { get; }

    /// <summary>Whether stdin is not a terminal, so a session without <c>--prompt</c> reads its prompt from it.</summary>
    bool IsInputRedirected { get; }

    /// <summary>Whether stdout is not a terminal, so no interactive session can run on it.</summary>
    bool IsOutputRedirected { get; }

    /// <summary>Opens the raw standard output, which the caller disposes; <c>prompt show</c> writes its bytes to it.</summary>
    Stream OpenStandardOutput();
}
