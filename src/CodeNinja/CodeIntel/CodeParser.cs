using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TreeSitter;

namespace CodeNinja.CodeIntel;

public sealed class CodeParser
{
    // Keyed by registration, so a test's throwaway definitions take their pool with them.
    private static readonly ConditionalWeakTable<LanguageDefinition, NativePool> _pools = new();

    public IReadOnlyList<SyntaxDiagnostic> ParseSyntax(LanguageDefinition language, string source)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(source);
        var stage = "native grammar loading";
        NativeGrammar? native = null;
        var succeeded = false;
        try
        {
            native = Rent(language);
            stage = "native parsing";
            using var tree = native.Parse(source);
            var diagnostics = SyntaxDiagnostics(tree.RootNode, source);
            succeeded = true;

            return diagnostics;
        }
        catch (Exception ex) when (ex is not CodeParserException)
        {
            throw new CodeParserException(language: language.Name, grammar: language.GrammarName, stage, ex);
        }
        finally
        {
            Release(language, native, succeeded);
        }
    }

    public ParseResult Parse(LanguageDefinition language, string source)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(source);
        var stage = "embedded query loading";
        NativeGrammar? native = null;
        var succeeded = false;
        try
        {
            var queryText = language.LoadTagsQuery();
            stage = "native grammar loading";
            native = Rent(language);
            stage = "native parsing";
            using var tree = native.Parse(source);
            stage = "tags query compilation";
            var query = native.Query ??= new Query(native.Language, queryText);
            stage = "tags query execution";
            using var cursor = new QueryCursor();
            cursor.Execute(query, tree.RootNode);
            var captures = Captures(cursor, new LineIndex(source));

            if (cursor.IsMatchLimitExceeded)
            {
                throw new InvalidOperationException("Native query cursor exceeded its match limit.");
            }

            var result = new ParseResult(language.Name, tree.RootNode.HasError, Array.AsReadOnly(captures.Distinct().ToArray()))
            {
                SyntaxDiagnostics = SyntaxDiagnostics(tree.RootNode, source)
            };
            succeeded = true;

            return result;
        }
        catch (Exception ex) when (ex is not CodeParserException)
        {
            throw new CodeParserException(language: language.Name, grammar: language.GrammarName, stage, ex);
        }
        finally
        {
            Release(language, native, succeeded);
        }
    }

    private static NativeGrammar Rent(LanguageDefinition language)
    {
        var pool = _pools.GetValue(language, static definition => new NativePool(definition));

        return pool.TryTake(out var native) ? native : new NativeGrammar(pool.CreateLanguage());
    }

    // A failed parse may leave native state unsafe to reuse.
    private static void Release(LanguageDefinition language, NativeGrammar? native, bool succeeded)
    {
        if (native is null)
        {
            return;
        }

        if (succeeded)
        {
            _pools.GetValue(language, static definition => new NativePool(definition)).Add(native);
        }
        else
        {
            native.Dispose();
        }
    }

    private static List<TagCapture> Captures(QueryCursor cursor, LineIndex lines)
    {
        var captures = new List<TagCapture>();
        foreach (var match in cursor.Matches)
        {
            AddCaptures(captures, match, lines);
        }

        return captures;
    }

    private static void AddCaptures(List<TagCapture> captures, QueryMatch match, LineIndex lines)
    {
        // The binding treats unknown directives such as strip! and select-adjacent! as metadata.
        var names = match.Captures.Where(c => c.Name == "name").ToArray();
        foreach (var tag in match.Captures.Where(c => c.Name.StartsWith("definition.", StringComparison.Ordinal)
                                                      || c.Name.StartsWith("reference.", StringComparison.Ordinal)))
        {
            var contained = names.Where(n => n.Node.StartIndex >= tag.Node.StartIndex
                                             && n.Node.EndIndex <= tag.Node.EndIndex).ToArray();

            // Some upstream patterns capture a sibling (e.g. call arguments) as @reference.call.
            foreach (var name in contained.Length > 0 ? contained : names)
            {
                captures.Add(new TagCapture(name.Node.Text, tag.Name, lines.Range(name.Node), lines.Range(tag.Node)));
            }
        }
    }

    private static IReadOnlyList<SyntaxDiagnostic> SyntaxDiagnostics(Node root, string source)
    {
        if (!root.HasError)
        {
            return [];
        }

        var lines = new LineIndex(source);
        var diagnostics = new List<SyntaxDiagnostic>();
        var nodes = new Stack<Node>();
        nodes.Push(root);
        while (nodes.TryPop(out var node))
        {
            AddDiagnostics(diagnostics, node, lines);

            // Errors can be anonymous or nested inside another error.
            foreach (var child in node.Children.Reverse())
            {
                if (child.HasError || child.IsError || child.IsMissing)
                {
                    nodes.Push(child);
                }
            }
        }

        return Array.AsReadOnly(diagnostics.ToArray());
    }

    private static void AddDiagnostics(List<SyntaxDiagnostic> diagnostics, Node node, LineIndex lines)
    {
        if (node.IsError)
        {
            diagnostics.Add(new SyntaxDiagnostic("ERROR", node.Type, lines.Range(node)));
        }

        if (node.IsMissing)
        {
            diagnostics.Add(new SyntaxDiagnostic("MISSING", node.Type, lines.Range(node)));
        }
    }

    private sealed class LineIndex
    {
        private readonly List<int> _lineStarts = [0];

        public LineIndex(string source)
        {
            for (var i = 0; i < source.Length; i++)
            {
                if (source[i] == '\n')
                {
                    _lineStarts.Add(i + 1);
                }
            }
        }

        public SourceRange Range(Node node)
        {
            return new SourceRange(Location(node.StartIndex), Location(node.EndIndex));
        }

        private SourceLocation Location(int offset)
        {
            var line = _lineStarts.BinarySearch(offset);
            if (line < 0)
            {
                line = ~line - 1;
            }

            return new SourceLocation(offset, line, offset - _lineStarts[line]);
        }
    }

    // Concurrent parses must never share a native parser or query.
    private sealed class NativePool(LanguageDefinition definition) : ConcurrentBag<NativeGrammar>
    {
        private readonly Lazy<Language>? _optional = definition.NativeLibraryPath is { } path
            ? new Lazy<Language>(() => LoadExplicitLanguage(path, definition.GrammarName))
            : null;

        public Language CreateLanguage() => _optional?.Value.Copy() ?? new Language(definition.GrammarName);

        private static unsafe Language LoadExplicitLanguage(string path, string grammar)
        {
            // The binding's string overload retries by bare name on failure. Never search for an optional grammar.
            if (!Path.IsPathFullyQualified(path))
            {
                throw new ArgumentException("An optional grammar requires an absolute library path.", nameof(path));
            }

            var handle = NativeLibrary.Load(path);
            try
            {
                var factory = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(handle, "tree_sitter_" + grammar.Replace('-', '_'));
                // Pooled copies point into static tables. Keep the module loaded for the life of the process.
                return new Language(factory());
            }
            catch
            {
                NativeLibrary.Free(handle);
                throw;
            }
        }
    }

    // Lazy initialization keeps failures attributed to the same stage as a fresh parse.
    private sealed class NativeGrammar(Language language) : IDisposable
    {
        private Parser? _parser;

        public Language Language { get; } = language;
        public Query? Query { get; set; }

        public void Dispose()
        {
            Query?.Dispose();
            _parser?.Dispose();
            Language.Dispose();
        }

        public Tree Parse(string source)
        {
            _parser ??= new Parser(Language);

            return _parser.Parse(source) ?? throw new InvalidOperationException("Native parser returned no tree.");
        }
    }
}
