using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

public sealed class AgyDialogScreenTests
{
    private const string Trust = """
                                 Accessing workspace:

                                 /tmp/project

                                 Do you trust the contents of this project?

                                 Antigravity CLI requires permission to read, edit, and execute files here.

                                 > Yes, I trust this folder
                                   No, exit

                                   ↑/↓ Navigate · enter Confirm
                                 """;
    private const string Status = "\n                                           plan · Gemini Neon · xhigh";

    [Fact]
    public void TrustDialog_UsesCurrentSelectionAndIdentifiesTheWorkspaceNotTheCursorOrStatus()
    {
        var screen = Trust + Status;
        Assert.True(AgyDialogScreen.HasFooter(screen));
        var dialog = AgyDialogScreen.Parse(screen + "\n\n");
        Assert.NotNull(dialog);
        Assert.Equal(screen, dialog.Screen);
        Assert.Equal(["Yes, I trust this folder", "No, exit"], dialog.Options);
        Assert.Equal(0, dialog.Current);
        Assert.Equal(["Enter"], dialog.KeysFor(0));
        Assert.Equal(["Down", "Enter"], dialog.KeysFor(1));

        var moved = AgyDialogScreen.Parse(Trust.Replace("> Yes", "  Yes").Replace("  No", "> No").ReplaceLineEndings("\r\n"));
        Assert.NotNull(moved);
        Assert.Equal(1, moved.Current);
        Assert.Equal(["Up", "Enter"], moved.KeysFor(0));
        Assert.Equal(["Enter"], moved.KeysFor(1));
        Assert.Equal(dialog.Key, moved.Key);
        Assert.NotEqual(dialog.Key, AgyDialogScreen.Parse(Trust.Replace("/tmp/project", "/tmp/other project"))!.Key);
        Assert.Equal(dialog.Key, AgyDialogScreen.Parse(Trust.Replace("to read, edit", "to read,\n  edit"))!.Key);
    }

    [Theory]
    [InlineData("Accessing workspace:", "User:")]
    [InlineData("/tmp/project", "")]
    [InlineData("/tmp/project", "Run this command?")]
    [InlineData("Do you trust the contents of this project?", "Allow tool call?")]
    [InlineData("Antigravity CLI", "Another program")]
    [InlineData("> Yes", "  Yes")]
    [InlineData("  No", "> No")]
    [InlineData("No, exit", "No, exit\n  Other")]
    [InlineData("Yes, I trust this folder", "Yes, run it")]
    public void AFooterWithoutTheExactTrustDialog_IsForTheUser(string original, string replacement)
    {
        var screen = Trust.Replace(original, replacement);
        Assert.True(AgyDialogScreen.HasFooter(screen));
        Assert.Null(AgyDialogScreen.Parse(screen));
    }

    [Fact]
    public void NoDialogInHistoryOrOrdinaryPrompts()
    {
        Assert.Null(AgyDialogScreen.Parse("Previously:\n" + Trust + Status));
        foreach (var screen in new[] { null, "", "> Ask anything", Trust + "\n> run a command?", Trust + Status + "\n> ", Trust.Replace("enter Confirm", "") })
        {
            Assert.False(AgyDialogScreen.HasFooter(screen));
            Assert.Null(AgyDialogScreen.Parse(screen));
        }
    }
}
