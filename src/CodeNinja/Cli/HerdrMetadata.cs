using System.Globalization;
using System.Text;
using CodeNinja.Session;

namespace CodeNinja.Cli;

// Only display data, never prompt, tool, question, or transcript text. SessionId is for local ordering, not a token.
internal sealed record HerdrMetadata(string SessionId, string? Model, string? Input, string? Output, string? Context, string Activity)
{
    private const string _Source = HerdrReporter.Name + ":metadata";
    private const string _DisplayPrefix = HerdrReporter.Name + " · ";
    private const int _MaxTextLength = 80;

    public static HerdrMetadata Create(
        string sessionId,
        string? model,
        UsageSnapshot usage,
        ContextFill? context,
        string activity)
    {
        return new HerdrMetadata(sessionId, model is null ? null : SafeText(model, _MaxTextLength),
            Count(usage.Input, usage), Count(usage.Output, usage), ContextText(context), activity);
    }

    public static List<string> Arguments(string pane, HerdrReport? report, string seq)
    {
        List<string> arguments = ["pane", "report-metadata", pane, "--source", _Source, "--agent", HerdrReporter.Name,
            "--applies-to-source", HerdrReporter.Name, "--seq", seq];
        var metadata = report?.Metadata;
        if (metadata?.Model is { } model)
        {
            arguments.AddRange(["--display-agent", _DisplayPrefix + SafeText(model, _MaxTextLength - _DisplayPrefix.Length)]);
        }
        else
        {
            arguments.Add("--clear-display-agent");
        }

        if (metadata is not null)
        {
            var context = metadata.Context is { } fill ? " · ctx " + fill : "";
            arguments.AddRange(["--state-label", "idle=" + Label(HerdrState.Idle, "Ready"),
                "--state-label", "done=" + Label(HerdrState.Idle, "Ready"),
                "--state-label", "working=" + Label(HerdrState.Working, "Working"),
                "--state-label", "blocked=" + Label(HerdrState.Blocked, "Waiting for input")]);

            string Label(HerdrState state, string fallback) => (report!.State == state ? metadata.Activity : fallback) + context;
        }
        else
        {
            arguments.Add("--clear-state-labels");
        }

        // The metadata guards only cover presentation, not tokens. Own unique keys, and clear every absent field.
        AddToken("codeninja_model", metadata?.Model);
        AddToken("codeninja_input_tokens", metadata?.Input);
        AddToken("codeninja_output_tokens", metadata?.Output);
        AddToken("codeninja_context", metadata?.Context);
        AddToken("codeninja_activity", metadata?.Activity);

        return arguments;

        void AddToken(string name, string? value)
        {
            arguments.AddRange(value is null ? ["--clear-token", name] : ["--token", name + "=" + value]);
        }
    }

    private static string? Count(UsageSum sum, UsageSnapshot usage) => sum.Known == 0 ? null
        : sum.Value.ToString(CultureInfo.InvariantCulture) + (sum.Known < usage.Calls || usage.MissingHistory ? "*" : "");

    private static string? ContextText(ContextFill? context)
    {
        if (context is null)
        {
            return null;
        }

        var tokens = Math.Max(0, context.Tokens);
        var estimate = context.Estimated ? "~" : "";
        return context.Window is int window and > 0
            ? FormattableString.Invariant($"{estimate}{decimal.Floor(tokens * 100m / window)}%")
            : FormattableString.Invariant($"{estimate}{tokens} tokens");
    }

    private static string? SafeText(string value, int length)
    {
        var safe = new StringBuilder(length);
        foreach (var rune in value.Trim().EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                safe.Append(' ');
            }
            else if (safe.Length + rune.Utf16SequenceLength <= length)
            {
                safe.Append(rune);
            }
            else
            {
                break;
            }

            if (safe.Length >= length)
            {
                break;
            }
        }

        return safe.ToString().Trim() is { Length: > 0 } text ? text : null;
    }
}
