using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using TreeSitter;

namespace CodeNinja.CodeIntel;

public sealed class CodeParser
{
    // Key by registration so custom queries have independent caches and can be collected.
    private static readonly ConditionalWeakTable<LanguageDefinition, Grammar> _grammars = new();

    // Tree-sitter retains arena and per-thread buffers after a parse. Bound both indexing and idle parser pools.
    internal static int MaxParallelism { get; } = Math.Min(Environment.ProcessorCount, 8);

    private enum ParseMode { Syntax, Definitions, Full }

    public IReadOnlyList<SyntaxDiagnostic> ParseSyntax(LanguageDefinition language, string source) =>
        ParseCore(language, source, ParseMode.Syntax).SyntaxDiagnostics;

    internal IReadOnlyList<TagCapture> ParseDefinitions(LanguageDefinition language, string source) =>
        ParseCore(language, source, ParseMode.Definitions).Captures;

    public ParseResult Parse(LanguageDefinition language, string source) => ParseCore(language, source, ParseMode.Full);

    private static ParseResult ParseCore(LanguageDefinition language, string source, ParseMode mode)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(source);

        return ParseCore(language, source.AsMemory(), mode);
    }

    internal IReadOnlyList<TagCapture> ParseDefinitions(LanguageDefinition language, ReadOnlyMemory<char> source) =>
        ParseCore(language, source, ParseMode.Definitions).Captures;

    private static ParseResult ParseCore(LanguageDefinition language, ReadOnlyMemory<char> source, ParseMode mode)
    {
        var stage = "managed grammar loading";
        try
        {
            var grammar = _grammars.GetValue(language, static definition => new Grammar(definition));
            var parser = grammar.Rent();
            stage = "managed parsing";
            using var input = new SourceText(source);
            ParseResult result;
            using (var tree = parser.Parse(input) ?? throw new InvalidOperationException("Parser returned no tree."))
            {
                var root = tree.RootNode;
                IReadOnlyList<TagCapture> captures = [];
                if (mode != ParseMode.Syntax)
                {
                    stage = "embedded query loading";
                    var queryText = language.LoadTagsQuery();
                    stage = "tags query compilation";
                    var tags = grammar.Compile(queryText, mode == ParseMode.Definitions);
                    stage = "tags query execution";
                    captures = tags.Extract(root, input, mode == ParseMode.Definitions, language.Traversal);
                }

                stage = "syntax diagnostics";
                result = new ParseResult(language.Name, root.HasError, captures)
                {
                    SyntaxDiagnostics = mode == ParseMode.Definitions ? Array.Empty<SyntaxDiagnostic>() : SyntaxDiagnostics(root, input)
                };
            }

            // Never reuse a parser after a failed execution.
            grammar.Return(parser);
            return result;
        }
        catch (Exception ex) when (ex is not CodeParserException)
        {
            throw new CodeParserException(language.Name, language.GrammarName, stage, ex);
        }
    }

    private sealed class Grammar(LanguageDefinition definition)
    {
        private readonly Language _language = LanguageRegistry.Default.LoadGrammar(definition.GrammarName);
        private readonly Stack<Parser> _parsers = new();
        private Tags? _tags;
        private Tags? _indexTags;

        // Compile only the requested query. Don't run the reference patterns just to discard their matches.
        public Tags Compile(string queryText, bool definitionsOnly)
        {
            lock (_parsers)
            {
                if (!definitionsOnly)
                {
                    return _tags ??= new Tags(new Query(_language, queryText));
                }

                if (_indexTags is null)
                {
                    var indexQuery = definition.IndexQuery(queryText);
                    _indexTags = indexQuery == queryText
                        ? _tags ??= new Tags(new Query(_language, queryText))
                        : new Tags(new Query(_language, indexQuery));
                }

                return _indexTags;
            }
        }

        public Parser Rent()
        {
            lock (_parsers)
            {
                if (_parsers.TryPop(out var cached))
                {
                    return cached;
                }
            }

            var parser = new Parser();
            if (!parser.SetLanguage(_language))
            {
                throw new InvalidOperationException("Incompatible managed grammar.");
            }

            return parser;
        }

        public void Return(Parser parser)
        {
            lock (_parsers)
            {
                if (_parsers.Count < MaxParallelism)
                {
                    _parsers.Push(parser);
                }
            }
        }
    }

    private sealed class Tags
    {
        private enum Kind { Other, Name, Definition, Reference }

        private readonly Query _query;
        private readonly string[] _names;
        private readonly Kind[] _kinds;
        private readonly bool[] _definitionPatterns;

        public Tags(Query query)
        {
            _query = query;
            _names = Enumerable.Range(0, (int)query.CaptureCount).Select(i => query.CaptureNameForId((uint)i)).ToArray();
            _kinds = _names.Select(Classify).ToArray();
            _definitionPatterns = new bool[query.PatternCount];
            for (uint pattern = 0; pattern < query.PatternCount; pattern++)
            {
                _definitionPatterns[pattern] = HasDefinition(pattern);
            }
        }

        private static Kind Classify(string name) => name switch
        {
            "name" => Kind.Name,
            _ when name.StartsWith("definition.", StringComparison.Ordinal) => Kind.Definition,
            _ when name.StartsWith("reference.", StringComparison.Ordinal) => Kind.Reference,
            _ => Kind.Other
        };

        private bool HasDefinition(uint pattern)
        {
            for (uint id = 0; id < _query.CaptureCount; id++)
            {
                if (_kinds[id] == Kind.Definition && _query.CaptureQuantifierForId(pattern, id) != Quantifier.Zero)
                {
                    return true;
                }
            }

            return false;
        }

        public IReadOnlyList<TagCapture> Extract(Node root, SourceText source, bool definitionsOnly, DefinitionTraversal? traversal)
        {
            var tags = new List<TagCapture>();
            // Cursors retain their largest capture buffers and references to nodes. Don't pool them.
            var cursor = new QueryCursor();
            // Filter before evaluating predicates rather than mutating the compiled pattern map:
            // TreeSitter.Managed 1.0.0's DisablePattern leaves the wildcard-root count stale.
            QueryTextProvider text = source.PredicateText;
            if (!definitionsOnly || traversal is null || root.HasError || traversal.CanUse?.Invoke(source.Span) == false)
            {
                Match(root);
            }
            else
            {
                // Limit pattern starts, not how far a pattern can reach to capture a name.
                cursor.SetMaxStartDepth(0);
                var walk = new TreeCursor(root);
                Node node;
                do
                {
                    node = walk.CurrentNode;
                    if (node.IsNamed)
                    {
                        Match(node);
                    }
                } while (MoveNext(walk, node.ChildCount > 0 && traversal.IsContainer(node.Type)));
            }

            return Array.AsReadOnly(tags.Distinct().ToArray());

            void Match(Node candidate)
            {
                cursor.Exec(_query, candidate);
                while (cursor.NextMatch(out var match))
                {
                    if ((definitionsOnly && !_definitionPatterns[match.PatternIndex]) || !match.SatisfiesTextPredicates(_query, text))
                    {
                        continue;
                    }

                    foreach (var tag in match.Captures)
                    {
                        var kind = _kinds[tag.Index];
                        if (kind == Kind.Definition || (!definitionsOnly && kind == Kind.Reference))
                        {
                            AddNames(tags, source, match.Captures, tag);
                        }
                    }
                }

                if (cursor.DidExceedMatchLimit)
                {
                    throw new InvalidOperationException("Query cursor exceeded its match limit.");
                }
            }
        }

        private void AddNames(List<TagCapture> tags, SourceText source, QueryCapture[] captures, QueryCapture tag)
        {
            bool Contained(Node node) => node.StartByte >= tag.Node.StartByte && node.EndByte <= tag.Node.EndByte;

            // Some upstream patterns capture a sibling (e.g. call arguments) as @reference.call.
            var hasContained = false;
            foreach (var capture in captures)
            {
                if (_kinds[capture.Index] == Kind.Name && Contained(capture.Node))
                {
                    hasContained = true;
                    break;
                }
            }

            foreach (var capture in captures)
            {
                if (_kinds[capture.Index] == Kind.Name && (!hasContained || Contained(capture.Node)))
                {
                    tags.Add(new TagCapture(source.Name(capture.Node), _names[tag.Index], source.Range(capture.Node), source.Range(tag.Node)));
                }
            }
        }
    }

    private static IReadOnlyList<SyntaxDiagnostic> SyntaxDiagnostics(Node root, SourceText source)
    {
        if (!root.HasError)
        {
            return [];
        }

        var diagnostics = new List<SyntaxDiagnostic>();
        var cursor = new TreeCursor(root);
        Node node;
        do
        {
            node = cursor.CurrentNode;
            if (node.IsError)
            {
                diagnostics.Add(new SyntaxDiagnostic("ERROR", node.Type, source.Range(node)));
            }

            if (node.IsMissing)
            {
                diagnostics.Add(new SyntaxDiagnostic("MISSING", node.Type, source.Range(node)));
            }

            // Errors may be anonymous, or nested inside another error. Skip whole healthy subtrees.
        } while (MoveNext(cursor, node.HasError));

        return Array.AsReadOnly(diagnostics.ToArray());
    }

    private static bool MoveNext(TreeCursor cursor, bool descend)
    {
        if (descend && cursor.GotoFirstChild())
        {
            return true;
        }

        while (!cursor.GotoNextSibling())
        {
            if (!cursor.GotoParent())
            {
                return false;
            }
        }

        return true;
    }

    // Keep UTF-16LE for error recovery and ranges. Bound the scratch space, not the size of files indexed.
    private sealed class SourceText : IParseInput, IDisposable
    {
        private const int ChunkChars = 8192;
        private ReadOnlyMemory<char> _text;
        private readonly byte[] _buffer;

        public SourceText(ReadOnlyMemory<char> text)
        {
            _text = text;
            _buffer = ArrayPool<byte>.Shared.Rent(Math.Min(text.Length, ChunkChars) * sizeof(char));
        }

        public ReadOnlySpan<char> Span => _text.Span;
        InputEncoding IParseInput.Encoding => InputEncoding.Utf16LE;
        public DecodeFunction? Decode => null;

        public ReadOnlyMemory<byte> Read(uint byteIndex, Point position)
        {
            var start = Units(byteIndex);
            if (start >= _text.Length)
            {
                return ReadOnlyMemory<byte>.Empty;
            }

            var length = Math.Min(ChunkChars, _text.Length - start);
            // The managed decoder treats a high surrogate at the end of a chunk as a complete character.
            if (start + length < _text.Length && char.IsHighSurrogate(_text.Span[start + length - 1]))
            {
                length--;
            }

            var written = Encoding.Unicode.GetBytes(_text.Span.Slice(start, length), _buffer);

            return _buffer.AsMemory(0, written);
        }

        public void Dispose()
        {
            // The pooled parser's lexer keeps its last IParseInput until the next parse.
            _text = default;
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        }

        private ReadOnlySpan<char> Text(Node node) => _text.Span[Units(node.StartByte)..Units(node.EndByte)];

        public string Name(Node node) => Text(node).ToString();

        public ReadOnlyMemory<byte> PredicateText(Node node)
        {
            var text = Text(node);
            // A predicate may compare two captures, so each operand needs independent storage.
            var bytes = new byte[Encoding.UTF8.GetByteCount(text)];
            Encoding.UTF8.GetBytes(text, bytes);

            return bytes;
        }

        public SourceRange Range(Node node) => new(Location(node.StartByte, node.StartPoint), Location(node.EndByte, node.EndPoint));

        private static SourceLocation Location(uint bytes, Point point) => new(Units(bytes), (int)point.Row, Units(point.Column));

        private static int Units(uint bytes) => (int)(bytes / sizeof(char));
    }
}
