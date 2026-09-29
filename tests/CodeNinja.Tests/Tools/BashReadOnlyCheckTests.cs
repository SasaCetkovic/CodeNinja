using CodeNinja.Config;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Tools;

public class BashReadOnlyCheckTests
{
    private static bool Check(string command) => BashReadOnlyCheck.IsReadOnly(command, BashToolSettings.DefaultReadOnlyPrefixes);

    [Theory]
    [InlineData("git log --format=\"%H;%s\"")]
    [InlineData("git log")]
    [InlineData("git diff HEAD~1 -- 'a b.cs'")]
    [InlineData("ls -la src")]
    [InlineData("cat 'x;y|z'")]
    [InlineData("grep -rn \"a > b\" src")]
    [InlineData("rg 'foo & bar'")]
    [InlineData("cat a\\;b")]
    [InlineData("  pwd  ")]
    [InlineData("head -n 5 \"file \\\" name\"")]
    [InlineData("wc -l $HOME/x")]
    public void ReadOnlyCommands_Allowed(string command)
    {
        Assert.True(Check(command), command);
    }

    [Theory]
    [InlineData("ls\nrm -rf x")]
    [InlineData("ls\rrm -rf x")]
    [InlineData("cat \"$(whoami)\"")]
    [InlineData("cat '$(whoami)'")]
    [InlineData("ls `x`")]
    [InlineData("ls '`x`'")]
    [InlineData("lsof")]
    [InlineData("rm x")]
    [InlineData("ls; rm x")]
    [InlineData("ls > f")]
    [InlineData("ls >f")]
    [InlineData("cat < f")]
    [InlineData("ls | sh")]
    [InlineData("ls && rm x")]
    [InlineData("ls & rm x")]
    [InlineData("cat 'unterminated")]
    [InlineData("cat \"unterminated")]
    [InlineData("git")]
    [InlineData("git push")]
    [InlineData("git logx")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"ls\"x")]
    public void OtherCommands_Blocked(string command)
    {
        Assert.False(Check(command), command);
    }

    [Fact]
    public void QuotedPrefixTokens_MatchAfterQuoteRemoval()
    {
        Assert.True(Check("'git' \"log\" -1"));
    }

    [Fact]
    public void CustomPrefixes_Replace_Defaults()
    {
        Assert.True(BashReadOnlyCheck.IsReadOnly("dotnet --info", ["dotnet --info"]));
        Assert.False(BashReadOnlyCheck.IsReadOnly("ls", ["dotnet --info"]));
    }

    [Fact]
    public void Tokenize_RemovesQuotesAndHonoursEscapes()
    {
        Assert.Equal(["git", "log", "--format=%H;%s"], BashReadOnlyCheck.Tokenize("git log --format=\"%H;%s\""));
        Assert.Equal(["a b", "c\"d", "e f", ""], BashReadOnlyCheck.Tokenize("'a b' \"c\\\"d\" e\\ f ''"));
    }
}
