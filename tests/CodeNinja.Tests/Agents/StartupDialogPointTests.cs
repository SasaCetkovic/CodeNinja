using System.Text;
using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Decisions;

namespace CodeNinja.Tests.Agents;

/// <summary>
/// The <c>claude.dialog</c> and <c>agy.dialog</c> decision points: one <c>option</c> choice over the dialog's labels, the state
/// <c>{dialog, task, mode}</c> with the screen cut to 8,000 UTF-8 bytes, a confident pick read back as its label, and no
/// opinion otherwise (the dialog is left to the user).
/// </summary>
public sealed class StartupDialogPointTests
{
    private static readonly ClaudeDialogPoint Point = new();

    private static StartupDialogInput Input(string screen = "Trust this folder?", string task = "explain  the\nmap") =>
        new(screen, ["No, exit", "Yes, I trust this folder", "No, exit"], task, "plan");

    private static DecisionResult Result(string? choice, double? confidence)
    {
        var answers = new Dictionary<string, DecisionAnswer> { ["option"] = new("choice", Choice: choice, Confidence: confidence) };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
        return new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }

    [Fact]
    public void BuildRequest_AsksOneChoiceOverTheDistinctLabels_WithTheScreenTaskAndModeAsTheState()
    {
        var request = Point.BuildRequest(Input());

        Assert.Equal("claude.dialog", Point.Name);
        Assert.Equal("Yes", Point.FormatChosen("Yes")?.GetString());
        Assert.Null(Point.FormatChosen(null));
        var question = Assert.IsType<ChoiceQuestion>(Assert.Single(request.Questions));
        Assert.Equal("option", question.Id);
        Assert.Equal(["No, exit", "Yes, I trust this folder"], question.Options.Keys);
        Assert.All(question.Options.Values, Assert.Null);
        Assert.Equal("""{"dialog":"Trust this folder?","task":"explain the map","mode":"plan"}""", request.State.ToWireText());
        // Within every request limit: nothing asks the engine to count or calculate.
        var enforced = DecisionLimits.Enforce(request);
        Assert.Equal(request.State.ToWireText(), enforced.State.ToWireText());
    }

    [Fact]
    public void Agy_UsesItsOwnQuestionAndSettingsButTheSameStateChoiceAndFallback()
    {
        var agy = new AgyDialogPoint();
        var input = Input();
        var request = agy.BuildRequest(input);

        Assert.Equal("agy.dialog", agy.Name);
        var question = Assert.IsType<ChoiceQuestion>(Assert.Single(request.Questions));
        Assert.Contains("Antigravity CLI", question.Instructions);
        Assert.DoesNotContain("Claude", question.Instructions);
        Assert.Equal("option", question.Id);
        Assert.Equal(["No, exit", "Yes, I trust this folder"], question.Options.Keys);
        Assert.Equal(Point.BuildRequest(input).State.ToWireText(), request.State.ToWireText());
        Assert.Equal("No, exit", agy.Interpret(input, Result("No, exit", 0.95), 0.7)?.Value);
        Assert.Null(agy.Interpret(input, Result("Yes", 0.95), 0.7));
        Assert.Null(agy.Fallback(input));
    }

    [Fact]
    public void BuildRequest_CutsTheScreenTo8000Bytes_RuneSafe()
    {
        string screen = new string('a', 7_998) + "😀😀";

        var state = JsonDocument.Parse(Point.BuildRequest(Input(screen)).State.ToWireText()).RootElement;

        string dialog = state.GetProperty("dialog").GetString()!;
        Assert.True(Encoding.UTF8.GetByteCount(dialog) <= StartupDialogPoint.MaxDialogBytes);
        Assert.EndsWith("a" + StartupDialogPoint.Ellipsis, dialog);
    }

    [Fact]
    public void Interpret_AConfidentLabel_IsThePick_AndAnythingElseIsNoOpinion()
    {
        var input = Input();

        var pick = Point.Interpret(input, Result("Yes, I trust this folder", 0.9), 0.7);
        Assert.Equal(("Yes, I trust this folder", 0.9), (pick!.Value, pick.Confidence));
        Assert.Null(Point.Interpret(input, Result("Maybe", 0.9), 0.7));
        Assert.Null(Point.Interpret(input, Result("No, exit", null), 0.7));
        Assert.Null(Point.Interpret(input, Result(null, 0.9), 0.7));
        Assert.Null(Point.Fallback(input));
        Assert.Equal(0.7, Point.DefaultThreshold);
    }
}
