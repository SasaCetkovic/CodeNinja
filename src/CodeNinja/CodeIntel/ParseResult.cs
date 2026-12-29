namespace CodeNinja.CodeIntel;

/// <summary>Zero-based line and column; columns and offsets count UTF-16 code units, ends are exclusive.</summary>
public readonly record struct SourceLocation(int Offset, int Line, int Column);

public readonly record struct SourceRange(SourceLocation Start, SourceLocation End);

public sealed record TagCapture(string Name, string CaptureName, SourceRange NameRange, SourceRange NodeRange);

public sealed record SyntaxDiagnostic(string Kind, string NodeType, SourceRange Range);

public sealed record ParseResult(string LanguageName, bool HasSyntaxErrors, IReadOnlyList<TagCapture> Captures)
{
    public IReadOnlyList<SyntaxDiagnostic> SyntaxDiagnostics { get; init; } = [];
}
