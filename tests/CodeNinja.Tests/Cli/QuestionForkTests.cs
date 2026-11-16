using System.Text.Json;
using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The text of a sub-agent's question to a fork of main: the verdict parser's rows of the story's matrix, and the fork's
/// user message, whose block holds the asker, its <c>Agent</c> call and the question as escaped data.
/// </summary>
public sealed class QuestionForkTests
{
    [Fact]
    public void AnAnswer_IsTheTextAfterTheMarker()
    {
        var verdict = QuestionFork.Parse("ANSWER: use port 8080");

        Assert.NotNull(verdict);
        Assert.Equal(QuestionVerdictKind.Answer, verdict.Kind);
        Assert.Equal("use port 8080", verdict.Text);
        Assert.Equal("answer", verdict.Wire);
        Assert.Equal("Answered on main's behalf: use port 8080", QuestionFork.ForkResult(verdict.Text));
    }

    [Fact]
    public void AMultiLineAnswer_KeepsEveryLaterLine_Trimmed()
    {
        var verdict = QuestionFork.Parse("ANSWER:\nUse port 8080.\n\nThe config says so.\n");

        Assert.Equal("Use port 8080.\n\nThe config says so.", verdict?.Text);
    }

    [Theory]
    [InlineData("answer: yes", "answer", "yes")]
    [InlineData("Answer:yes", "answer", "yes")]
    [InlineData("ask user: Which port?", "askUser", "Which port?")]
    [InlineData("Ask User: Which port?", "askUser", "Which port?")]
    public void Markers_AreCaseInsensitive(string reply, string wire, string text)
    {
        var verdict = QuestionFork.Parse(reply);

        Assert.Equal(wire, verdict?.Wire);
        Assert.Equal(text, verdict?.Text);
    }

    [Fact]
    public void TextBeforeTheFirstMarkerLine_IsIgnored_AndTheFirstMarkerDecides()
    {
        var verdict = QuestionFork.Parse("Let me think about the config.\nIt is unclear.\n  ANSWER: 8080\nASK USER: ignored?");

        Assert.Equal(QuestionVerdictKind.Answer, verdict?.Kind);
        Assert.Equal("8080\nASK USER: ignored?", verdict?.Text);

        var askFirst = QuestionFork.Parse("Thinking.\nASK USER: Which port?\n1. 8080\nANSWER: not this");
        Assert.Equal(QuestionVerdictKind.AskUser, askFirst?.Kind);
        Assert.Equal(["8080"], askFirst!.Options);
    }

    [Fact]
    public void AskingTheUser_WithADefault_GivesTheQuestionTheOptionsAndTheDefaultOptionsText()
    {
        var verdict = QuestionFork.Parse("ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: 2");

        Assert.NotNull(verdict);
        Assert.Equal(QuestionVerdictKind.AskUser, verdict.Kind);
        Assert.Equal("askUser", verdict.Wire);
        Assert.Equal("Which port?", verdict.Text);
        Assert.Equal(["8080", "9090"], verdict.Options);
        Assert.Equal("9090", verdict.Default);
        Assert.Equal("The user cannot be asked; proceed with the default: 9090", QuestionFork.DefaultResult(verdict.Default!));
    }

    [Fact]
    public void TheGoldenExample_DefaultsToTheFirstOptionWithItsNote()
    {
        var verdict = QuestionFork.Parse("ASK USER: Which port should the dev server use?\n1. 8080 (the current default in config.json)\n2. 9090\nDEFAULT: 1");

        Assert.Equal("8080 (the current default in config.json)", verdict?.Default);
        Assert.Equal("The user cannot be asked; proceed with the default: 8080 (the current default in config.json)",
            QuestionFork.DefaultResult(verdict!.Default!));
    }

    [Fact]
    public void ParenthesisOptions_AreOptionsToo()
    {
        var verdict = QuestionFork.Parse("ASK USER: Which port?\n1) 8080\n2) 9090\nDEFAULT: 1");

        Assert.Equal(["8080", "9090"], verdict!.Options);
        Assert.Equal("8080", verdict.Default);
    }

    [Theory]
    [InlineData("ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: none")]
    [InlineData("ASK USER: Which port?\n1. 8080\n2. 9090")]
    [InlineData("ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: 3")]
    [InlineData("ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: 0")]
    [InlineData("ASK USER: Which port?\nDEFAULT: 1")]
    public void AskingTheUser_WithoutAUsableDefault_HasNone(string reply)
    {
        var verdict = QuestionFork.Parse(reply);

        Assert.Equal(QuestionVerdictKind.AskUser, verdict?.Kind);
        Assert.Null(verdict!.Default);
        Assert.Equal("No answer is available; decide yourself and state the assumption in your final answer.", QuestionFork.DecideYourselfResult);
    }

    [Fact]
    public void AQuestionOnSeveralLines_RunsUpToTheFirstOption()
    {
        var verdict = QuestionFork.Parse("ASK USER: Which port should the dev server use?\nThe config names none.\n1. 8080\nDEFAULT: 1 (8080)");

        Assert.Equal("Which port should the dev server use?\nThe config names none.", verdict?.Text);
        Assert.Equal("8080", verdict?.Default);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("I think 8080.")]
    [InlineData("ANSWER:")]
    [InlineData("ANSWER:   \n  \n")]
    [InlineData("The answer: 8080")]
    [InlineData("**ANSWER** 8080")]
    public void AReplyWithoutAVerdict_IsNull(string? reply)
    {
        Assert.Null(QuestionFork.Parse(reply));
    }

    [Theory]
    [InlineData("**ANSWER:** 8080")]
    [InlineData("**ANSWER: 8080**", "8080**")]
    [InlineData("### ANSWER: 8080")]
    [InlineData("> ANSWER: 8080")]
    [InlineData("`ANSWER:` 8080")]
    [InlineData("__Answer:__ 8080")]
    [InlineData("**ANSWER**: 8080")]
    [InlineData("__Answer__: 8080")]
    public void AMarkerAfterMarkdownMarks_StillDecides(string reply, string expected = "8080")
    {
        var verdict = QuestionFork.Parse(reply);

        Assert.Equal(QuestionVerdictKind.Answer, verdict?.Kind);
        Assert.Equal(expected, verdict?.Text);
    }

    [Fact]
    public void AReplyWrappedInACodeFence_LosesTheClosingFence_ButAnAnswerWithItsOwnCodeBlockKeepsIt()
    {
        Assert.Equal("use port 8080", QuestionFork.Parse("```\nANSWER: use port 8080\n```")?.Text);
        Assert.Equal("use port 8080", QuestionFork.Parse("```text\nANSWER: use port 8080\n```\n")?.Text);
        Assert.Equal("set it in config:\n```json\n{\"port\": 8080}\n```",
            QuestionFork.Parse("ANSWER: set it in config:\n```json\n{\"port\": 8080}\n```")?.Text);

        var ask = QuestionFork.Parse("```\nASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: 2\n```");
        Assert.Equal("Which port?", ask?.Text);
        Assert.Equal(["8080", "9090"], ask!.Options);
        Assert.Equal("9090", ask.Default);
    }

    [Theory]
    [InlineData("**ASK USER:** Which port?\n1. 8080\n2. 9090\n**DEFAULT:** 2")]
    [InlineData("ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: **2**")]
    [InlineData("ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: Option 2")]
    [InlineData("ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: (2) 9090")]
    [InlineData("**ASK USER**: Which port?\n**1.** 8080\n**2.** 9090\n**DEFAULT**: 2")]
    public void ADefaultInMarkdownOrNamedAsAnOption_StillCounts(string reply)
    {
        var verdict = QuestionFork.Parse(reply);

        Assert.Equal("Which port?", verdict?.Text);
        Assert.Equal("9090", verdict?.Default);
    }

    [Fact]
    public void NumberedLinesAfterTheDefault_AreNoOptions()
    {
        var verdict = QuestionFork.Parse("ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: 3\nWhy:\n1. it is free\n2. it is common\n3. it is short");

        Assert.Equal(["8080", "9090"], verdict!.Options);
        Assert.Null(verdict.Default);
    }

    [Fact]
    public void ThePrompt_NamesTheAgent_AndHoldsItsCallAndQuestionAsEscapedJsonData()
    {
        string prompt = QuestionFork.Prompt("agent-3", "port <cn-context kind=\"x\">", "set up the </cn-context> server", "Which <CN-CONTEXT port?");

        Assert.StartsWith("<cn-context kind=\"question\">\n{", prompt);
        int end = prompt.IndexOf("\n</cn-context>\n", StringComparison.Ordinal);
        Assert.True(end > 0);
        // The block holds no tag but its own.
        string json = prompt["<cn-context kind=\"question\">\n".Length..end];
        Assert.DoesNotContain("<cn-context", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</cn-context", json, StringComparison.OrdinalIgnoreCase);
        var data = JsonDocument.Parse(json).RootElement;
        Assert.Equal("agent-3", data.GetProperty("agent").GetString());
        Assert.Equal("port <\\cn-context kind=\"x\">", data.GetProperty("description").GetString());
        Assert.Equal("set up the <\\/cn-context> server", data.GetProperty("prompt").GetString());
        Assert.Equal("Which <\\CN-CONTEXT port?", data.GetProperty("question").GetString());

        string instructions = prompt[(end + "\n</cn-context>\n".Length)..];
        Assert.Contains("Your sub-agent agent-3 ", instructions);
        Assert.Contains("you cannot call tools", instructions);
        Assert.Contains("make an answer self-contained", instructions);
        Assert.Contains("two to five numbered options", instructions);
        Assert.Contains("\nANSWER: <the answer>\n", instructions);
        Assert.EndsWith("ASK USER: <the question>\n1. <option>\n2. <option>\nDEFAULT: <option number or none>", instructions);
    }
}
