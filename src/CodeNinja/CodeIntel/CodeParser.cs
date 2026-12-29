using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using TreeSitter;

namespace CodeNinja.CodeIntel;

public sealed class CodeParser
{
    // Key by registration so custom queries have independent caches and can be collected.
    private static readonly ConditionalWeakTable<LanguageDefinition, Grammar> _grammars = new();

    public IReadOnlyList<SyntaxDiagnostic> ParseSyntax(LanguageDefinition language, string source) =>
        ParseCore(language, source, includeTags: false).SyntaxDiagnostics;

    public ParseResult Parse(LanguageDefinition language, string source) => ParseCore(language, source, includeTags: true);

    private static ParseResult ParseCore(LanguageDefinition language, string source, bool includeTags)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(source);
        var stage = "managed grammar loading";
        try
        {
            var grammar = _grammars.GetValue(language, static definition => new Grammar(definition));
            var parser = grammar.Rent();
            stage = "managed parsing";
            using var input = new SourceText(source);
            ParseResult result;
            using (var tree = parser.ParseStringEncoding(input.Bytes, InputEncoding.Utf16LE) ?? throw new InvalidOperationException("Parser returned no tree."))
            {
                var root = tree.RootNode;
                IReadOnlyList<TagCapture> captures = [];
                if (includeTags)
                {
                    stage = "embedded query loading";
                    var queryText = language.LoadTagsQuery();
                    stage = "tags query compilation";
                    var tags = grammar.Compile(queryText);
                    stage = "tags query execution";
                    captures = tags.Extract(root, input);
                }

                stage = "syntax diagnostics";
                result = new ParseResult(language.Name, root.HasError, captures) { SyntaxDiagnostics = SyntaxDiagnostics(root, input) };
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

        // The compiled query is read-only. Each parse gets its own parser and query cursor.
        public Tags Compile(string queryText)
        {
            lock (_parsers)
            {
                return _tags ??= new Tags(new Query(_language, queryText));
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
                if (_parsers.Count < Environment.ProcessorCount)
                {
                    _parsers.Push(parser);
                }
            }
        }
    }

    private sealed class Tags(Query query)
    {
        private readonly string[] _names = Enumerable.Range(0, (int)query.CaptureCount).Select(i => query.CaptureNameForId((uint)i)).ToArray();

        public IReadOnlyList<TagCapture> Extract(Node root, SourceText source)
        {
            var tags = new List<TagCapture>();
            var cursor = new QueryCursor();
            // Matches (unlike NextMatch) evaluates text predicates. Only their operands must be UTF-8.
            foreach (var match in cursor.Matches(query, root, node => Encoding.UTF8.GetBytes(source.Name(node))))
            {
                foreach (var tag in match.Captures)
                {
                    var kind = _names[tag.Index];
                    if (kind.StartsWith("definition.", StringComparison.Ordinal) || kind.StartsWith("reference.", StringComparison.Ordinal))
                    {
                        AddNames(tags, source, match.Captures, tag);
                    }
                }
            }

            if (cursor.DidExceedMatchLimit)
            {
                throw new InvalidOperationException("Query cursor exceeded its match limit.");
            }

            return Array.AsReadOnly(tags.Distinct().ToArray());
        }

        private void AddNames(List<TagCapture> tags, SourceText source, QueryCapture[] captures, QueryCapture tag)
        {
            bool Contained(Node node) => node.StartByte >= tag.Node.StartByte && node.EndByte <= tag.Node.EndByte;

            // Some upstream patterns capture a sibling (e.g. call arguments) as @reference.call.
            var hasContained = false;
            foreach (var capture in captures)
            {
                if (_names[capture.Index] == "name" && Contained(capture.Node))
                {
                    hasContained = true;
                    break;
                }
            }

            foreach (var capture in captures)
            {
                if (_names[capture.Index] == "name" && (!hasContained || Contained(capture.Node)))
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
        while (true)
        {
            var node = cursor.CurrentNode;
            if (node.IsError)
            {
                diagnostics.Add(new SyntaxDiagnostic("ERROR", node.Type, source.Range(node)));
            }

            if (node.IsMissing)
            {
                diagnostics.Add(new SyntaxDiagnostic("MISSING", node.Type, source.Range(node)));
            }

            // Errors may be anonymous, or nested inside another error. Skip whole healthy subtrees.
            if (node.HasError && cursor.GotoFirstChild())
            {
                continue;
            }

            while (!cursor.GotoNextSibling())
            {
                if (!cursor.GotoParent())
                {
                    return Array.AsReadOnly(diagnostics.ToArray());
                }
            }
        }
    }

    // Use the same UTF-16 input as the old binding: byte counts affect error recovery as well as ranges.
    // One contiguous buffer avoids splitting surrogate pairs at the managed string reader's chunk boundary.
    private sealed class SourceText : IDisposable
    {
        private readonly string _text;
        private readonly byte[] _buffer;

        public SourceText(string text)
        {
            _text = text;
            _buffer = ArrayPool<byte>.Shared.Rent(checked(text.Length * sizeof(char)));
            var length = Encoding.Unicode.GetBytes(text, _buffer);
            Bytes = _buffer.AsMemory(0, length);
        }

        public ReadOnlyMemory<byte> Bytes { get; }

        public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);

        public string Name(Node node) => _text[Units(node.StartByte)..Units(node.EndByte)];

        public SourceRange Range(Node node) => new(Location(node.StartByte, node.StartPoint), Location(node.EndByte, node.EndPoint));

        private static SourceLocation Location(uint bytes, Point point) => new(Units(bytes), (int)point.Row, Units(point.Column));

        private static int Units(uint bytes) => (int)(bytes / sizeof(char));
    }
}
