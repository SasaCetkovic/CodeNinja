using System.Globalization;
using System.Text;
using CodeNinja.Session;

namespace CodeNinja.Cli;

// Only display data, never prompt, tool, question, or transcript text. SessionId is for local ordering, not a token.
internal sealed record HerdrMetadata(string SessionId, string? ProfileName, string? Model, string? Input, string? Output, string? Context, string Activity, string? Effort = null)
{
    private const string _Source = HerdrReporter.Name + ":metadata";
    private const int _MaxTextLength = 80;

    public static HerdrMetadata Create(
        string sessionId,
        string profileName,
        string? model,
        UsageSnapshot usage,
        ContextFill? context,
        string activity,
        string? effort = null)
    {
        return new HerdrMetadata(sessionId, SafeText(profileName, _MaxTextLength), model is null ? null : SafeText(model, _MaxTextLength),
            Count(usage.Input, usage), Count(usage.Output, usage), ContextText(context), activity, SafeText(effort ?? "provider default", _MaxTextLength));
    }

    public static List<string> Arguments(string pane, HerdrReport? report, string seq)
    {
        List<string> arguments = ["pane", "report-metadata", pane, "--source", _Source, "--agent", HerdrReporter.Name,
            "--applies-to-source", HerdrReporter.Name, "--seq", seq];
        var metadata = report?.Metadata;
        arguments.AddRange(metadata?.ProfileName is { } profile ? ["--display-agent", profile] : ["--clear-display-agent"]);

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
        AddToken("codeninja_model", "Model", metadata?.Model);
        AddToken("codeninja_effort", "Effort", metadata?.Effort);
        AddToken("codeninja_input_tokens", "Input", metadata?.Input);
        AddToken("codeninja_output_tokens", "Output", metadata?.Output);
        AddToken("codeninja_context", "Context", metadata?.Context);
        AddToken("codeninja_activity", "Activity", metadata?.Activity);

        return arguments;

        void AddToken(string name, string label, string? value)
        {
            // Herdr hides a row only when all its tokens are absent.
            arguments.AddRange(value is null
                ? ["--clear-token", name, "--clear-token", name + "_label"]
                : ["--token", name + "=" + value, "--token", name + "_label=" + label]);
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
