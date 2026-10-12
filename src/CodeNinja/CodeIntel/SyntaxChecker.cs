namespace CodeNinja.CodeIntel;

/// <summary>A binding-free seam for checking the completed file mutation.</summary>
public interface ISyntaxChecker
{
    bool SupportsPath(string filePath);

    /// <summary>The syntax errors of the file at <paramref name="filePath" />; empty for a language it does not know.</summary>
    Task<IReadOnlyList<SyntaxDiagnostic>> CheckAsync(string filePath, CancellationToken cancellationToken = default);
}

/// <summary>Reads disk content and selects the grammar through the shared language registry.</summary>
public sealed class SyntaxChecker : ISyntaxChecker
{
    private readonly CodeParser _parser = new();
    private readonly LanguageRegistry _registry;

    public SyntaxChecker(LanguageRegistry? registry = null)
    {
        _registry = registry ?? LanguageRegistry.Default;
    }

    public bool SupportsPath(string filePath)
    {
        return _registry.FindByPath(filePath) != null;
    }

    public async Task<IReadOnlyList<SyntaxDiagnostic>> CheckAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var language = _registry.FindByPath(filePath);

        if (language == null) return [];
        var source = await File.ReadAllTextAsync(filePath, cancellationToken);

        return _parser.ParseSyntax(language, source);
    }
}
