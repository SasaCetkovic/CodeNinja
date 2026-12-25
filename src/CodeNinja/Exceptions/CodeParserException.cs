using System.Runtime.InteropServices;

namespace CodeNinja.Exceptions;

// Syntax errors belong in ParseResult so callers can still use captures from malformed source.
public sealed class CodeParserException : Exception
{
    public CodeParserException(string language, string grammar, string stage, Exception innerException)
        : base(DescribeFailure(language, grammar, stage, innerException.Message), innerException)
    {
    }

    private static string DescribeFailure(string language, string grammar, string stage, string detail)
    {
        return $"TreeSitter.DotNet 1.3.0 contract failed for {language} (grammar {grammar}) " +
               $"on {RuntimeInformation.RuntimeIdentifier} during {stage}: {detail}. " +
               "Fallback: build natives from the binding repository at 8cae484bc033dac6e492ed15166877f3d784850f or fork it.";
    }
}
