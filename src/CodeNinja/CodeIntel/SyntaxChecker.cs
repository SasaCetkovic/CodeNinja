namespace CodeNinja.CodeIntel;

/// <summary>A binding-free seam for checking the completed file mutation.</summary>
public interface ISyntaxChecker
{
    bool SupportsPath(string filePath);
    Task<IReadOnlyList<SyntaxDiagnostic>> CheckAsync(string filePath);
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

    public async Task<IReadOnlyList<SyntaxDiagnostic>> CheckAsync(string filePath)
    {
        var language = _registry.FindByPath(filePath);

        if (language == null) return [];
        var source = await File.ReadAllTextAsync(filePath).ConfigureAwait(false);

        return _parser.ParseSyntax(language, source);
    }
}