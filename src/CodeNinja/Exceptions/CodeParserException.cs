using System.Runtime.InteropServices;
using CodeNinja.CodeIntel;

namespace CodeNinja.Exceptions;

/// <summary>A native, query or resource contract fault, distinct from malformed source.</summary>
public sealed class CodeParserException : Exception
{
    public CodeParserException(LanguageDefinition language, string stage, Exception innerException)
        : base(DescribeFailure(language, stage, innerException.Message), innerException)
    {
    }

    private static string DescribeFailure(LanguageDefinition language, string stage, string detail)
    {
        return $"TreeSitter.DotNet 1.3.0 contract failed for {language.Name} (grammar {language.GrammarName}) " +
               $"on {RuntimeInformation.RuntimeIdentifier} during {stage}: {detail}. " +
               "Fallback: build natives from the binding repository at 8cae484bc033dac6e492ed15166877f3d784850f or fork it.";
    }
}
