namespace CodeNinja.CodeIntel;

public interface ISyntaxChecker
{
    bool SupportsPath(string filePath);

    Task<IReadOnlyList<SyntaxDiagnostic>> CheckAsync(string filePath, CancellationToken cancellationToken = default);
}

public sealed class SyntaxChecker : ISyntaxChecker
{
    private readonly CodeParser _parser = new();
    private readonly LanguageRegistry _registry = LanguageRegistry.Default;

    public bool SupportsPath(string filePath)
    {
        return _registry.FindByPath(filePath) != null;
    }

    public async Task<IReadOnlyList<SyntaxDiagnostic>> CheckAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var language = _registry.FindByPath(filePath);

        if (language == null)
        {
            return [];
        }

        var source = await File.ReadAllTextAsync(filePath, cancellationToken);

        return _parser.ParseSyntax(language, source);
    }
}
