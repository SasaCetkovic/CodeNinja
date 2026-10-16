namespace CodeNinja.Cli;

/// <summary>How a known failure ends a command: its exit code, and the line written to stderr (null for none).</summary>
internal sealed record ExitFailure(int Code, string? Message);
