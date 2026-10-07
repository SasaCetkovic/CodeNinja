using CodeNinja.Config;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Tools;

public class PowerShellReadOnlyCheckTests
{
    private static bool Check(string command) =>
        PowerShellReadOnlyCheck.IsReadOnly(command, PowerShellToolSettings.DefaultReadOnlyPrefixes);

    [Theory]
    [InlineData("Get-Content 'a b.txt'")]
    [InlineData("git log -1")]
    [InlineData("get-childitem src")]
    [InlineData("GET-CONTENT README.md")]
    [InlineData("Git Log --oneline")]
    [InlineData("Get-Content '$HOME/x'")]
    [InlineData("Select-String -Pattern 'a;b|c&d>e<f(g)h{i}' -Path src")]
    [InlineData("Select-String -Pattern \"a;b|c&d>e<f(g)h{i}\" -Path src")]
    [InlineData("Get-Content 'it''s.txt'")]
    [InlineData("Get-Content \"say \"\"hi\"\".txt\"")]
    [InlineData("Test-Path -Path src\tdocs")]
    [InlineData("  Get-Location  ")]
    [InlineData("Resolve-Path ./src")]
    [InlineData("dir -Recurse")]
    [InlineData("rg 'foo & bar'")]
    [InlineData("Get-ChildItem -Filter *.cs # a comment")]
    [InlineData("Select-String -Pattern '-%' -Path src")]
    public void ReadOnlyCommands_Allowed(string command)
    {
        Assert.True(Check(command), command);
    }

    [Theory]
    [InlineData("$x")]
    [InlineData("Get-Content $HOME/x")]
    [InlineData("Get-Content \"$HOME/x\"")]
    [InlineData("Get-Content \"$(rm x)\"")]
    [InlineData("Get-Content (rm x)")]
    [InlineData("(rm x)")]
    [InlineData("Get-Content @(rm x)")]
    [InlineData("Get-Content { rm x }")]
    [InlineData("Get-Content a}")]
    [InlineData("Get-Content a)")]
    [InlineData("Get-Content `a")]
    [InlineData("Get-Content 'a`b'")]
    [InlineData("Get-Content a; Remove-Item a")]
    [InlineData("Get-Content a | Remove-Item")]
    [InlineData("Get-Content a & rm x")]
    [InlineData("& rm x")]
    [InlineData("Get-Content a > b")]
    [InlineData("Get-Content a 2>&1")]
    [InlineData("Get-Content < a")]
    [InlineData("Get-Content a\nRemove-Item a")]
    [InlineData("Get-Content a\rRemove-Item a")]
    [InlineData("Get-Content a\u0085Remove-Item a")]
    [InlineData("Get-Content a\u2028Remove-Item a")]
    [InlineData("Get-Content a\u2029Remove-Item a")]
    [InlineData("Get-Content \u2018a\u2019")]
    [InlineData("Get-Content 'a\u2019; rm x")]
    [InlineData("Get-Content \u201Aa")]
    [InlineData("Get-Content \u201Ba")]
    [InlineData("Get-Content \u201Ca\u201D")]
    [InlineData("Get-Content \u201Ea")]
    [InlineData("git log --% '| Out-File injected.txt #'")]
    [InlineData("git log --%")]
    [InlineData("git log --% x")]
    [InlineData("git log \u2013\u2013% x")]
    [InlineData("git log -\u2014% x")]
    [InlineData("Get-Content 'a --% b'")]
    [InlineData("Get-Content 'unterminated")]
    [InlineData("Get-Content \"unterminated")]
    [InlineData("Get-Content 'a''")]
    [InlineData("Remove-Item x")]
    [InlineData("Get-ContentX a")]
    [InlineData("git")]
    [InlineData("git push")]
    [InlineData("head README.md")]
    [InlineData("")]
    [InlineData("   ")]
    public void OtherCommands_Blocked(string command)
    {
        Assert.False(Check(command), command);
    }

    [Fact]
    public void Tokenize_RemovesQuotesByPowerShellRules()
    {
        Assert.Equal(["Get-Content", "it's $x", "a\"b", "c d", "e"],
            PowerShellReadOnlyCheck.Tokenize("Get-Content 'it''s $x' \"a\"\"b\" c' 'd \t e"));
        Assert.Equal(["Get-Content", ""], PowerShellReadOnlyCheck.Tokenize("Get-Content ''"));
    }

    [Fact]
    public void QuotedPrefixTokens_MatchAfterQuoteRemoval()
    {
        Assert.True(Check("'git' \"log\" -1"));
    }

    [Fact]
    public void ConfiguredPrefixes_Replace_TheDefaults_MatchingWholeTokensIgnoringCase()
    {
        Assert.True(PowerShellReadOnlyCheck.IsReadOnly("dotnet --INFO", ["dotnet --info"]));
        Assert.False(PowerShellReadOnlyCheck.IsReadOnly("dotnet --infox", ["dotnet --info"]));
        Assert.False(PowerShellReadOnlyCheck.IsReadOnly("Get-Content a", ["dotnet --info"]));
        Assert.False(PowerShellReadOnlyCheck.IsReadOnly("Get-Content a", []));
        Assert.False(PowerShellReadOnlyCheck.IsReadOnly("Get-Content", ["Get-Content a"]));
    }
}
