using System.Runtime.InteropServices;

namespace CodeNinja.CodeIntel;

/// <summary>Zero-based line and column; columns and offsets count UTF-16 code units, ends are exclusive.</summary>
public sealed record SourceLocation(int Offset, int Line, int Column);

public sealed record SourceRange(SourceLocation Start, SourceLocation End);

/// <summary>A tags match with the symbol's name range and the definition/reference node's range.</summary>
public sealed record TagCapture(string Name, string CaptureName, SourceRange NameRange, SourceRange NodeRange);

/// <summary>An ERROR or MISSING node, including anonymous punctuation and zero-width missing nodes.</summary>
public sealed record SyntaxDiagnostic(string Kind, string NodeType, SourceRange Range);

public sealed record ParseResult(string LanguageName, bool HasSyntaxErrors, IReadOnlyList<TagCapture> Captures)
{
    public IReadOnlyList<SyntaxDiagnostic> SyntaxDiagnostics { get; init; } = [];
}

/// <summary>A native, query or resource contract fault, distinct from malformed source.</summary>
public sealed class CodeParserException : Exception
{
    public CodeParserException(LanguageDefinition language, string stage, Exception innerException)
        : base(DescribeFailure(language, stage, innerException.Message), innerException)
    {
    }

    private static string DescribeFailure(LanguageDefinition language, string stage, string detail)
    {
        return $"R5 TreeSitter.DotNet 1.3.0 contract failed for {language.Name} (grammar {language.GrammarName}) " +
               $"on {RuntimeInformation.RuntimeIdentifier} during {stage}: {detail}. " +
               "Fallback: build natives from the binding repository at 8cae484bc033dac6e492ed15166877f3d784850f or fork it.";
    }
}