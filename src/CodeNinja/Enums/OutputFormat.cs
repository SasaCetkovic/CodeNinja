namespace CodeNinja.Enums;

/// <summary>
///     The value of <c>--output-format</c>: <see cref="Text" /> prints only a one-shot run's final answer on stdout,
///     <see cref="Jsonl" /> writes the run's events there as JSON Lines (<see cref="Cli.JsonLinesOutput" />).
/// </summary>
public enum OutputFormat
{
    Text,
    Jsonl
}
