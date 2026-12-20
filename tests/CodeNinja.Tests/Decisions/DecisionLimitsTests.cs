using System.Text;
using CodeNinja.Decisions;
using CodeNinja.Exceptions;

namespace CodeNinja.Tests.Decisions;

/// <summary><see cref="DecisionLimits.Enforce"/>: request shapes Jev rejects, and the last-resort cut of an oversized state.</summary>
public class DecisionLimitsTests
{
    private const string TruncationMarker = "…[truncated]";

    private static ChoiceQuestion Choice(int options) =>
        new("c", "Pick the best option.", Enumerable.Range(0, options).ToDictionary(i => $"o{i}", string? (i) => $"option {i}"));

    private static ScoreQuestion Score(int levels) =>
        new("s", "Rate it.", Enumerable.Range(0, levels).Select(i => $"l{i}").ToList());

    [Theory]
    [InlineData("valid", true)]
    [InlineData("Does this account for the change?", true)]
    [InlineData("Is this a summary of the file?", true)]
    [InlineData("no-options", false)]
    [InlineData("256-options", false)]
    [InlineData("1-level", false)]
    [InlineData("11-levels", false)]
    [InlineData("duplicate-ids", false)]
    [InlineData("empty-id", false)]
    [InlineData("no-questions", false)]
    [InlineData("How many files match?", false)]
    [InlineData("CALCULATE the cost.", false)]
    [InlineData("how\tmany are there", false)]
    public void Enforce_PassesAValidRequestUnchanged_AndRejectsShapesJevRefuses(string shape, bool valid)
    {
        DecisionQuestion[] questions = shape switch
        {
            "valid" => [Choice(255), Score(2)],
            "no-options" => [Choice(0)],
            "256-options" => [Choice(256)],
            "1-level" => [Score(1)],
            "11-levels" => [Score(11)],
            "duplicate-ids" => [new NoulQuestion("a", "Is it risky?"), new NoulQuestion("a", "Is it safe?")],
            "empty-id" => [new NoulQuestion("", "Is it risky?")],
            "no-questions" => [],
            _ => [new NoulQuestion("q", shape)]
        };
        var request = new DecisionRequest("s", questions);

        if (valid) Assert.Same(request, DecisionLimits.Enforce(request));
        else Assert.Throws<DecisionRequestException>(() => DecisionLimits.Enforce(request));
    }

    [Fact]
    public void Enforce_OversizedState_TruncatesWithinBudgetAtCharBoundary()
    {
        // Multi-byte characters make sure truncation never splits a UTF-8 sequence or a surrogate pair.
        string state = string.Concat(Enumerable.Repeat("ab€😀", 20_000));
        var question = Choice(10);

        var enforced = DecisionLimits.Enforce(new DecisionRequest(state, [question]));
        var enforcedText = enforced.State.ToWireText();

        Assert.EndsWith(TruncationMarker, enforcedText);
        int total = Encoding.UTF8.GetByteCount(enforcedText) + DecisionLimits.QuestionBytes(question);
        Assert.InRange(total, DecisionLimits.MaxStateAndQuestionBytes - 8, DecisionLimits.MaxStateAndQuestionBytes);
        string prefix = enforcedText[..^TruncationMarker.Length];
        Assert.StartsWith(prefix, state, StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(prefix[^1]));
        Assert.Equal(enforcedText, DecisionLimits.Enforce(new DecisionRequest(state, [question])).State.ToWireText());
    }

    [Theory]
    [InlineData(32, true)]
    [InlineData(33, false)]
    public void Enforce_StructuredStateOverMaxDepth_BecomesTextState(int depth, bool staysObject)
    {
        var leaf = new System.Text.Json.Nodes.JsonObject();
        var current = leaf;
        for (int i = 1; i < depth; i++)
        {
            current = new System.Text.Json.Nodes.JsonObject { ["a"] = current };
        }

        var enforced = DecisionLimits.Enforce(new DecisionRequest(current, [new NoulQuestion("q", "Is it risky?")]));

        Assert.Equal(staysObject, enforced.State.IsObject);
    }
}
