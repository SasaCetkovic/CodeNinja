using TreeSitter;

namespace CodeNinja.CodeIntel;

/// <summary>Executes the same native parse and tags-query pipeline for every registration.</summary>
public sealed class CodeParser
{
    /// <summary>Parse syntax independently of embedded tags queries and query capture limits.</summary>
    public IReadOnlyList<SyntaxDiagnostic> ParseSyntax(LanguageDefinition language, string source)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(source);
        var stage = "native grammar loading";
        try
        {
            using var nativeLanguage = new Language(language.GrammarName);
            stage = "native parsing";
            using var parser = new Parser(nativeLanguage);
            using var tree = parser.Parse(source) ?? throw new InvalidOperationException("Native parser returned no tree.");

            return SyntaxDiagnostics(tree.RootNode, source);
        }
        catch (Exception ex) when (ex is not CodeParserException)
        {
            throw new CodeParserException(language, stage, ex);
        }
    }

    public ParseResult Parse(LanguageDefinition language, string source)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(source);
        var stage = "embedded query loading";
        try
        {
            var queryText = language.LoadTagsQuery();
            stage = "native grammar loading";
            using var nativeLanguage = new Language(language.GrammarName);
            stage = "native parsing";
            using var parser = new Parser(nativeLanguage);
            using var tree = parser.Parse(source) ?? throw new InvalidOperationException("Native parser returned no tree.");
            stage = "tags query compilation";
            using var query = new Query(nativeLanguage, queryText);
            stage = "tags query execution";
            using var cursor = new QueryCursor();
            cursor.Execute(query, tree.RootNode);
            var lineStarts = new List<int> { 0 };
            for (var i = 0; i < source.Length; i++)
                if (source[i] == '\n')
                    lineStarts.Add(i + 1);

            var captures = new List<TagCapture>();
            foreach (var match in cursor.Matches)
            {
                // The binding handles built-in predicates and retains unknown directives as metadata.
                // R5 intentionally does not execute strip!, select-adjacent! or user directives.
                var names = match.Captures.Where(c => c.Name == "name").ToArray();
                foreach (var tag in match.Captures.Where(c => c.Name.StartsWith("definition.", StringComparison.Ordinal)
                                                              || c.Name.StartsWith("reference.", StringComparison.Ordinal)))
                {
                    var contained = names.Where(n => n.Node.StartIndex >= tag.Node.StartIndex
                                                     && n.Node.EndIndex <= tag.Node.EndIndex).ToArray();

                    // Some upstream patterns capture a sibling (e.g. call arguments) as @reference.call.
                    foreach (var name in contained.Length > 0 ? contained : names)
                        captures.Add(new TagCapture(name.Node.Text, tag.Name, Range(name.Node), Range(tag.Node)));
                }
            }

            if (cursor.IsMatchLimitExceeded)
                throw new InvalidOperationException("Native query cursor exceeded its match limit.");

            return new ParseResult(language.Name, tree.RootNode.HasError, Array.AsReadOnly(captures.Distinct().ToArray()))
            {
                SyntaxDiagnostics = SyntaxDiagnostics(tree.RootNode, source)
            };

            SourceRange Range(Node node)
            {
                return new SourceRange(Location(node.StartIndex), Location(node.EndIndex));
            }

            SourceLocation Location(int offset)
            {
                var line = lineStarts.BinarySearch(offset);
                if (line < 0) line = ~line - 1;

                return new SourceLocation(offset, line, offset - lineStarts[line]);
            }
        }
        catch (Exception ex) when (ex is not CodeParserException)
        {
            throw new CodeParserException(language, stage, ex);
        }
    }

    private static IReadOnlyList<SyntaxDiagnostic> SyntaxDiagnostics(Node root, string source)
    {
        if (!root.HasError) return [];

        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < source.Length; i++)
            if (source[i] == '\n')
                lineStarts.Add(i + 1);

        var diagnostics = new List<SyntaxDiagnostic>();
        var nodes = new Stack<Node>();
        nodes.Push(root);
        while (nodes.TryPop(out var node))
        {
            if (node.IsError)
                diagnostics.Add(new SyntaxDiagnostic("ERROR", node.Type, Range(node)));

            if (node.IsMissing)
                diagnostics.Add(new SyntaxDiagnostic("MISSING", node.Type, Range(node)));

            // Include anonymous children and continue below errors: every native error node is reported.
            foreach (var child in node.Children.Reverse())
                if (child.HasError || child.IsError || child.IsMissing)
                    nodes.Push(child);
        }

        return Array.AsReadOnly(diagnostics.ToArray());

        SourceRange Range(Node node)
        {
            return new SourceRange(Location(node.StartIndex), Location(node.EndIndex));
        }

        SourceLocation Location(int offset)
        {
            var line = lineStarts.BinarySearch(offset);
            if (line < 0) line = ~line - 1;

            return new SourceLocation(offset, line, offset - lineStarts[line]);
        }
    }
}