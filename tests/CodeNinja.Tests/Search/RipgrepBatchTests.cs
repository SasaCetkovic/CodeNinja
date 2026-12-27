using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Search;

namespace CodeNinja.Tests.Search;

public sealed class RipgrepBatchTests
{
    [Theory]
    [InlineData("", 3)]
    [InlineData("\U0001F600", 3)]
    [InlineData("a\\", 3)]
    [InlineData("a\tb\\", 8)]
    [InlineData("a b\\\\", 10)]
    [InlineData("a\"b", 7)]
    [InlineData("a\\\"b", 9)]
    public void WindowsArgumentLength_IncludesSeparatorQuotingAndEscapes(string argument, int units)
    {
        Assert.Equal(units, RipgrepRunner.WindowsArgumentLength(argument));
    }

    [Fact]
    public void BatchArguments_CountsTheExecutableOptionsAndTerminatorAtTheWindowsLimit()
    {
        var executable = ExecutablePaths.Require(ExecutablePaths.Ripgrep);
        string[] options = ["-e", "a\"b", "--"];
        var prefix = $"\"{executable}\" -e \"a\\\"b\" -- ";
        var file = new string('x', 32_767 - prefix.Length - 1); // Reserve the final NUL.
        var batches = RipgrepRunner.BatchArguments(options, [file, "last"], 500);

        if (OperatingSystem.IsWindows())
        {
            Assert.Collection(batches,
                first => Assert.Equal([.. options, file], first),
                second => Assert.Equal([.. options, "last"], second));
            Assert.Throws<SearchException>(() => RipgrepRunner.BatchArguments(options, [file + "x"], 500).ToList());
        }
        else
        {
            // Grep's Unix file-count policy is not constrained by CreateProcessW.
            Assert.Equal([.. options, file, "last"], Assert.Single(batches));
        }
    }
}
