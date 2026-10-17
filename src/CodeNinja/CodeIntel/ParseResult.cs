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
