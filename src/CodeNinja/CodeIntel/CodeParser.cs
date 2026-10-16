using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using TreeSitter;

namespace CodeNinja.CodeIntel;

/// <summary>
///     Executes the same native parse and tags-query pipeline for every registration. Instances are safe for concurrent
///     use: each call rents a native grammar, parser and compiled tags query from a per-language pool (A1), so none is ever
///     used by two threads at once, and returns them after a successful call; a call that fails discards what it rented.
///     The stages a <see cref="CodeParserException" /> names, and their order, are those of a fresh build.
/// </summary>
public sealed class CodeParser
{
    // Keyed by registration, so a test's throwaway definitions take their pool with them.
    private static readonly ConditionalWeakTable<LanguageDefinition, NativePool> _pools = new();

    /// <summary>Parse syntax independently of embedded tags queries and query capture limits.</summary>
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
            throw new CodeParserException(language, stage, ex);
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
            var lineStarts = new List<int> { 0 };
            for (var i = 0; i < source.Length; i++)
            {
                if (source[i] == '\n')
                {
                    lineStarts.Add(i + 1);
                }
            }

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
                    {
                        captures.Add(new TagCapture(name.Node.Text, tag.Name, Range(name.Node), Range(tag.Node)));
                    }
                }
            }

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

            SourceRange Range(Node node)
            {
                return new SourceRange(Location(node.StartIndex), Location(node.EndIndex));
            }

            SourceLocation Location(int offset)
            {
                var line = lineStarts.BinarySearch(offset);
                if (line < 0)
                {
                    line = ~line - 1;
                }

                return new SourceLocation(offset, line, offset - lineStarts[line]);
            }
        }
        catch (Exception ex) when (ex is not CodeParserException)
        {
            throw new CodeParserException(language, stage, ex);
        }
        finally
        {
            Release(language, native, succeeded);
        }
    }

    /// <summary>A pooled grammar with its parser, or a new one (which can fail: the grammar loading stage).</summary>
    private static NativeGrammar Rent(LanguageDefinition language)
    {
        return _pools.GetValue(language, static _ => new NativePool()).TryTake(out var native)
            ? native
            : new NativeGrammar(language.GrammarName);
    }

    /// <summary>
    ///     Gives a rented grammar back to the pool once the call's tree and cursor are gone, or disposes it after a failure,
    ///     whose native state is not trusted again.
    /// </summary>
    private static void Release(LanguageDefinition language, NativeGrammar? native, bool succeeded)
    {
        if (native is null)
        {
            return;
        }

        if (succeeded)
        {
            _pools.GetValue(language, static _ => new NativePool()).Add(native);
        }
        else
        {
            native.Dispose();
        }
    }

    private static IReadOnlyList<SyntaxDiagnostic> SyntaxDiagnostics(Node root, string source)
    {
        if (!root.HasError)
        {
            return [];
        }

        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] == '\n')
            {
                lineStarts.Add(i + 1);
            }
        }

        var diagnostics = new List<SyntaxDiagnostic>();
        var nodes = new Stack<Node>();
        nodes.Push(root);
        while (nodes.TryPop(out var node))
        {
            if (node.IsError)
            {
                diagnostics.Add(new SyntaxDiagnostic("ERROR", node.Type, Range(node)));
            }

            if (node.IsMissing)
            {
                diagnostics.Add(new SyntaxDiagnostic("MISSING", node.Type, Range(node)));
            }

            // Include anonymous children and continue below errors: every native error node is reported.
            foreach (var child in node.Children.Reverse())
            {
                if (child.HasError || child.IsError || child.IsMissing)
                {
                    nodes.Push(child);
                }
            }
        }

        return Array.AsReadOnly(diagnostics.ToArray());

        SourceRange Range(Node node)
        {
            return new SourceRange(Location(node.StartIndex), Location(node.EndIndex));
        }

        SourceLocation Location(int offset)
        {
            var line = lineStarts.BinarySearch(offset);
            if (line < 0)
            {
                line = ~line - 1;
            }

            return new SourceLocation(offset, line, offset - lineStarts[line]);
        }
    }

    /// <summary>Idle native grammars of one language; each is used by one call at a time.</summary>
    private sealed class NativePool : ConcurrentBag<NativeGrammar>;

    /// <summary>
    ///     One native grammar and, once used, the parser bound to it and the compiled tags query. They are used together,
    ///     by one call at a time; the parser and the query are created in the stages a fresh build would create them.
    /// </summary>
    private sealed class NativeGrammar(string grammarName) : IDisposable
    {
        private Parser? _parser;

        public Language Language { get; } = new(grammarName);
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
