using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using CodeNinja.Lsp;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     Type-aware navigation through the user's language servers: the nine read-only operations of Claude Code's
///     <c>LSP</c> tool, with results as <c>path:line:col</c> lines that carry the source text.
/// </summary>
public sealed class LspTool
{
    public const string Name = "LSP";

    private const int _MaxLines = 200;
    private const int _MaxSourceChars = 200;

    private const string _Description =
        "Type-aware code navigation through the language server for the file's language (C#, Go, Python, Rust, " +
        "TypeScript/TSX and JavaScript/JSX; the servers are installed by the user). Operations: goToDefinition, " +
        "goToImplementation, findReferences (the declaration included), hover, documentSymbol (the outline of file_path), " +
        "workspaceSymbol (search the project for query), prepareCallHierarchy, incomingCalls and outgoingCalls. " +
        "file_path is an absolute path, required for every operation; it picks the server. Every operation except " +
        "documentSymbol and workspaceSymbol needs line (1-based) and exactly one of character (1-based column) or symbol " +
        "(an identifier on that line; its first whole-word occurrence is used). Locations come back as " +
        "path:line:col: source line. The first call for a language starts its server and may wait while it loads the " +
        "project. Reads current disk content on each call.";

    private const string _Schema = """
                                   {
                                     "type": "object",
                                     "properties": {
                                       "operation": {
                                         "type": "string",
                                         "enum": ["goToDefinition", "goToImplementation", "findReferences", "hover", "documentSymbol", "workspaceSymbol", "prepareCallHierarchy", "incomingCalls", "outgoingCalls"],
                                         "description": "The operation to run"
                                       },
                                       "file_path": { "type": "string", "description": "The absolute path of a source file; it picks the language server" },
                                       "line": { "type": "integer", "minimum": 1, "description": "The 1-based line of the position (every operation except documentSymbol and workspaceSymbol)" },
                                       "character": { "type": "integer", "minimum": 1, "description": "The 1-based column of the position, in UTF-16 code units; give this or symbol" },
                                       "symbol": { "type": "string", "minLength": 1, "description": "An identifier on line; its first whole-word occurrence is the position; give this or character" },
                                       "query": { "type": "string", "minLength": 1, "pattern": "\\S", "description": "The symbol name to search the project for (workspaceSymbol only)" }
                                     },
                                     "required": ["operation", "file_path"],
                                     "additionalProperties": false
                                   }
                                   """;

    /// <summary>The operations, each with the server capability it needs and whether it takes a position.</summary>
    private static readonly Dictionary<string, Operation> _operations = new(StringComparer.Ordinal)
    {
        ["goToDefinition"] = new Operation("definitionProvider", TakesPosition: true),
        ["goToImplementation"] = new Operation("implementationProvider", TakesPosition: true),
        ["findReferences"] = new Operation("referencesProvider", TakesPosition: true),
        ["hover"] = new Operation("hoverProvider", TakesPosition: true),
        ["documentSymbol"] = new Operation("documentSymbolProvider", TakesPosition: false),
        ["workspaceSymbol"] = new Operation("workspaceSymbolProvider", TakesPosition: false),
        ["prepareCallHierarchy"] = new Operation("callHierarchyProvider", TakesPosition: true),
        ["incomingCalls"] = new Operation("callHierarchyProvider", TakesPosition: true),
        ["outgoingCalls"] = new Operation("callHierarchyProvider", TakesPosition: true)
    };

    /// <summary>LSP <c>SymbolKind</c> names in lower case, indexed by kind number minus one.</summary>
    private static readonly string[] _kinds =
    [
        "file", "module", "namespace", "package", "class", "method", "property", "field", "constructor", "enum", "interface",
        "function", "variable", "constant", "string", "number", "boolean", "array", "object", "key", "null", "enummember",
        "struct", "event", "operator", "typeparameter"
    ];

    private readonly LspManager _manager;

    public LspTool(LspManager manager)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
    }

    public ToolFunction Create()
    {
        return new ToolFunction(Name, _Description, _Schema, ToolAccess.Read, ExecuteAsync, managesOwnTimeout: true);
    }

    private async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteOperationAsync(args, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"error: LSP failed: {DisplayText.OneLine(ex.Message)}";
        }
    }

    private async Task<string> ExecuteOperationAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        // The schema's enum and requirements are checked again: a client may strip them (the Anthropic one drops oneOf).
        var operation = ToolArgs.GetString(args, "operation");
        if (operation is null || !_operations.TryGetValue(operation, out var spec))
        {
            return $"error: operation must be one of {string.Join(", ", _operations.Keys)}";
        }

        if (!TryFindServer(args, out var file, out var error))
        {
            return error;
        }

        Position? position = null;
        string? query = null;
        if (spec.TakesPosition)
        {
            var resolved = await ResolvePositionAsync(args, operation, file.Path, cancellationToken);
            if (!resolved.Succeeded)
            {
                return resolved.Error;
            }

            position = resolved.Position;
        }
        else if (operation == "workspaceSymbol")
        {
            query = ToolArgs.GetString(args, "query");
            if (string.IsNullOrWhiteSpace(query))
            {
                return "error: query is required for workspaceSymbol and must not be blank";
            }
        }

        return await _manager.RunAsync(
            file.Server,
            file.Path,
            operation,
            spec.Capability,
            (lsp, token) => RunAsync(lsp, operation, file.Path, position, query, token),
            cancellationToken);
    }

    /// <summary>
    ///     The call's absolute <c>file_path</c>, normalized, and the language server for it; false with the <c>error:</c>
    ///     line when the path is not absolute, no server supports it, or it names no existing file.
    /// </summary>
    private bool TryFindServer(AIFunctionArguments args, [NotNullWhen(true)] out ServedFile? file, [NotNullWhen(false)] out string? error)
    {
        file = null;
        if (!ToolArgs.TryGetAbsoluteFilePath(args, out var path, out error))
        {
            return false;
        }

        path = Path.GetFullPath(path);
        var server = _manager.ServerFor(path);
        if (server is null)
        {
            error = $"error: LSP supports {LspServers.SupportedLanguages} files: {path}";

            return false;
        }

        error = ToolArgs.ExistingFileError(path);
        if (error is not null)
        {
            return false;
        }

        file = new ServedFile(path, server);

        return true;
    }

    /// <summary>
    ///     The 0-based position <c>line</c> and <c>character</c> or <c>symbol</c> name, checked against the file's current
    ///     text; or the <c>error:</c> line for the argument that is missing or out of range.
    /// </summary>
    private static async Task<PositionResult> ResolvePositionAsync(AIFunctionArguments args, string operation, string path, CancellationToken cancellationToken)
    {
        var line = ToolArgs.GetInt(args, "line");
        if (!Has(args, "line"))
        {
            return PositionResult.Failed($"error: line is required for {operation}");
        }

        if (line is not >= 1)
        {
            return PositionResult.Failed("error: line must be a positive integer");
        }

        var hasCharacter = Has(args, "character");
        if (hasCharacter == Has(args, "symbol"))
        {
            return PositionResult.Failed($"error: provide exactly one of character or symbol for {operation}");
        }

        string text;
        try
        {
            text = await File.ReadAllTextAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return PositionResult.Failed($"error: cannot read {path}: {DisplayText.OneLine(ex.Message)}");
        }

        var lines = SplitLines(text);
        if (line > lines.Count)
        {
            return PositionResult.Failed($"error: line {line} is past the end of {path} ({lines.Count} lines)");
        }

        var lineText = lines[line.Value - 1];

        return hasCharacter
            ? CharacterPosition(args, line.Value, lineText, path)
            : SymbolPosition(args, line.Value, lineText, path);
    }

    /// <summary>The position of the 1-based <c>character</c> on the 1-based <paramref name="line" />.</summary>
    private static PositionResult CharacterPosition(AIFunctionArguments args, int line, string lineText, string path)
    {
        var character = ToolArgs.GetInt(args, "character");
        if (character is not >= 1)
        {
            return PositionResult.Failed("error: character must be a positive integer");
        }

        if (character > lineText.Length + 1)
        {
            return PositionResult.Failed($"error: character {character} is past the end of line {line} of {path} ({lineText.Length} characters)");
        }

        return PositionResult.Resolved(new Position(line - 1, character.Value - 1));
    }

    /// <summary>The position of the <c>symbol</c> name on the 1-based <paramref name="line" /> (see <see cref="FindSymbol" />).</summary>
    private static PositionResult SymbolPosition(AIFunctionArguments args, int line, string lineText, string path)
    {
        var symbol = ToolArgs.GetString(args, "symbol");
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return PositionResult.Failed("error: symbol must not be blank");
        }

        var column = FindSymbol(lineText, symbol);

        return column < 0
            ? PositionResult.Failed($"error: symbol '{DisplayText.OneLine(symbol)}' is not on line {line} of {path}")
            : PositionResult.Resolved(new Position(line - 1, column));
    }

    private static async Task<string> RunAsync(
        LspServer server,
        string operation,
        string path,
        Position? position,
        string? query,
        CancellationToken cancellationToken)
    {
        var uri = LspUri.FromPath(path);
        var at = position is { } p ? $"{path}:{p.Line + 1}:{p.Character + 1}" : path;
        var sources = new SourceLines(cancellationToken);

        switch (operation)
        {
            case "goToDefinition":
                return LocationLines(await server.RequestAsync("textDocument/definition", PositionParams(), LspJsonContext.Default.LspTextDocumentPositionParams, cancellationToken), sources)
                       ?? $"No definition found at {at}";
            case "goToImplementation":
                return LocationLines(await server.RequestAsync("textDocument/implementation", PositionParams(), LspJsonContext.Default.LspTextDocumentPositionParams, cancellationToken), sources)
                       ?? $"No implementations found at {at}";
            case "findReferences":
                var pos = position!.Value;
                var references = new LspReferenceParams(
                    new LspTextDocumentIdentifier(uri),
                    new LspPositionParam(pos.Line, pos.Character),
                    new LspReferenceContext(IncludeDeclaration: true));

                return LocationLines(await server.RequestAsync("textDocument/references", references, LspJsonContext.Default.LspReferenceParams, cancellationToken), sources)
                       ?? $"No references found at {at}";
            case "hover":
                return HoverText(await server.RequestAsync("textDocument/hover", PositionParams(), LspJsonContext.Default.LspTextDocumentPositionParams, cancellationToken))
                       ?? $"No hover information found at {at}";
            case "documentSymbol":
                var outline = await server.RequestAsync(
                    "textDocument/documentSymbol",
                    new LspDocumentSymbolParams(new LspTextDocumentIdentifier(uri)),
                    LspJsonContext.Default.LspDocumentSymbolParams,
                    cancellationToken);

                return DocumentSymbolLines(outline, path) ?? $"No symbols found in {path}";
            case "workspaceSymbol":
                return WorkspaceSymbolLines(await server.RequestAsync("workspace/symbol", new LspWorkspaceSymbolParams(query), LspJsonContext.Default.LspWorkspaceSymbolParams, cancellationToken))
                       ?? $"No symbols found for query '{DisplayText.OneLine(query!)}'";
        }

        var items = await server.RequestAsync("textDocument/prepareCallHierarchy", PositionParams(), LspJsonContext.Default.LspTextDocumentPositionParams, cancellationToken);
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
        {
            return $"No call hierarchy item found at {at}";
        }

        if (operation == "prepareCallHierarchy")
        {
            return Limit(items.EnumerateArray().Select(ItemLine).Distinct().ToList());
        }

        // The first item is the one the position names; it is sent back as the server returned it (with its data).
        var item = new LspCallHierarchyItemParams(items[0]);
        if (operation == "incomingCalls")
        {
            return IncomingCallLines(await server.RequestAsync("callHierarchy/incomingCalls", item, LspJsonContext.Default.LspCallHierarchyItemParams, cancellationToken), sources)
                   ?? $"No incoming calls found at {at}";
        }

        return OutgoingCallLines(await server.RequestAsync("callHierarchy/outgoingCalls", item, LspJsonContext.Default.LspCallHierarchyItemParams, cancellationToken))
               ?? $"No outgoing calls found at {at}";

        LspTextDocumentPositionParams PositionParams()
        {
            var pos = position!.Value;

            return new LspTextDocumentPositionParams(
                new LspTextDocumentIdentifier(uri),
                new LspPositionParam(pos.Line, pos.Character));
        }
    }

    /// <summary>
    ///     <c>Location</c>, <c>Location[]</c> or <c>LocationLink[]</c> as sorted, deduplicated <c>path:line:col: source</c>
    ///     lines; null when there are none.
    /// </summary>
    private static string? LocationLines(JsonElement result, SourceLines sources)
    {
        var locations = new List<Location>();
        if (result.ValueKind == JsonValueKind.Object)
        {
            AddLocation(locations, result);
        }
        else if (result.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in result.EnumerateArray())
            {
                AddLocation(locations, entry);
            }
        }

        if (locations.Count == 0)
        {
            return null;
        }

        // Sorted and deduplicated first, so only the lines shown read their source.
        return Limit(
            locations.Distinct().OrderBy(l => l.Target, StringComparer.Ordinal).ThenBy(l => l.Line).ThenBy(l => l.Character).ToList(),
            l => WithSource(l, sources));
    }

    private static void AddLocation(List<Location> locations, JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (entry.TryGetProperty("targetUri", out var targetUri))
        {
            var range = entry.TryGetProperty("targetSelectionRange", out var selection) ? selection : Property(entry, "targetRange");
            locations.Add(LocationOf(targetUri.GetString(), range));
        }
        else if (entry.TryGetProperty("uri", out var uri))
        {
            locations.Add(LocationOf(uri.GetString(), Property(entry, "range")));
        }
    }

    private static string? HoverText(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("contents", out var contents))
        {
            return null;
        }

        var parts = new List<string>();
        AddHover(parts, contents);
        var text = string.Join("\n\n", parts.Select(p => p.Trim()).Where(p => p.Length > 0));

        return text.Length == 0 ? null : text;
    }

    /// <summary><c>MarkupContent</c> gives its value; a <c>MarkedString</c> its text, or a fenced block for a language.</summary>
    private static void AddHover(List<string> parts, JsonElement contents)
    {
        switch (contents.ValueKind)
        {
            case JsonValueKind.String:
                parts.Add(contents.GetString() ?? "");

                break;
            case JsonValueKind.Array:
                foreach (var part in contents.EnumerateArray())
                {
                    AddHover(parts, part);
                }

                break;
            case JsonValueKind.Object when StringProperty(contents, "value") is { } value:
                parts.Add(!contents.TryGetProperty("kind", out _) && StringProperty(contents, "language") is { Length: > 0 } language
                    ? $"```{language}\n{value}\n```"
                    : value);

                break;
        }
    }

    /// <summary>
    ///     <c>DocumentSymbol[]</c> as <c>path:start-end: kind name</c> lines, children indented two spaces per level, or
    ///     <c>SymbolInformation[]</c> as flat lines; siblings in source order. Null when there are none.
    /// </summary>
    private static string? DocumentSymbolLines(JsonElement result, string path)
    {
        if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
        {
            return null;
        }

        var lines = new List<string>();
        AddSymbolLines(lines, result, 0, path);

        return lines.Count == 0 ? null : Limit(lines);
    }

    /// <summary>
    ///     Adds a line for each symbol in source order, indented two spaces per <paramref name="depth" />, each followed by
    ///     its children's lines; a symbol without a location is in <paramref name="path" />.
    /// </summary>
    private static void AddSymbolLines(List<string> lines, JsonElement symbols, int depth, string path)
    {
        foreach (var symbol in symbols.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object)
                     .OrderBy(s => Start(SymbolRange(s)).Line).ThenBy(s => Start(SymbolRange(s)).Character))
        {
            var target = symbol.TryGetProperty("location", out var location) ? Target(StringProperty(location, "uri")) : path;
            var range = SymbolRange(symbol);
            lines.Add($"{new string(' ', depth * 2)}{target}:{Start(range).Line + 1}-{EndLine(range)}: {Kind(symbol)} {SymbolName(symbol)}");
            if (symbol.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                AddSymbolLines(lines, children, depth + 1, path);
            }
        }
    }

    /// <summary><c>SymbolInformation[]</c> or <c>WorkspaceSymbol[]</c> in the server's order; null when there are none.</summary>
    private static string? WorkspaceSymbolLines(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var lines = new List<string>();
        foreach (var symbol in result.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object))
        {
            var location = Property(symbol, "location");
            var target = Target(StringProperty(location, "uri"));
            var place = location.ValueKind == JsonValueKind.Object && location.TryGetProperty("range", out var range)
                ? $"{target}:{Start(range).Line + 1}:{Start(range).Character + 1}"
                : target;
            lines.Add($"{place}: {Kind(symbol)} {SymbolName(symbol)}{Container(StringProperty(symbol, "containerName"))}");
        }

        return lines.Count == 0 ? null : Limit(lines.Distinct().ToList());
    }

    /// <summary>A call hierarchy item at its selection range: <c>path:line:col: kind name (in detail)</c>.</summary>
    private static string ItemLine(JsonElement item)
    {
        var start = Start(Property(item, "selectionRange"));

        return $"{Target(StringProperty(item, "uri"))}:{start.Line + 1}:{start.Character + 1}: {Kind(item)} {SymbolName(item)}{Container(StringProperty(item, "detail"))}";
    }

    /// <summary>One line per call site: <c>path:line:col: kind caller: source</c>, sorted; null when there are none.</summary>
    private static string? IncomingCallLines(JsonElement result, SourceLines sources)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var calls = new List<IncomingCall>();
        foreach (var call in result.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object))
        {
            AddIncomingCalls(calls, call);
        }

        if (calls.Count == 0)
        {
            return null;
        }

        return Limit(
            calls.Distinct().OrderBy(c => c.Site.Target, StringComparer.Ordinal).ThenBy(c => c.Site.Line).ThenBy(c => c.Site.Character).ToList(),
            c => IncomingCallLine(c, sources));
    }

    /// <summary>A <c>CallHierarchyIncomingCall</c>'s sites: each of its <c>fromRanges</c>, else the caller's selection range.</summary>
    private static void AddIncomingCalls(List<IncomingCall> calls, JsonElement call)
    {
        var from = Property(call, "from");
        var uri = StringProperty(from, "uri");
        var caller = $"{Kind(from)} {SymbolName(from)}";
        if (call.TryGetProperty("fromRanges", out var ranges) && ranges.ValueKind == JsonValueKind.Array && ranges.GetArrayLength() > 0)
        {
            foreach (var range in ranges.EnumerateArray())
            {
                calls.Add(new IncomingCall(LocationOf(uri, range), caller));
            }
        }
        else
        {
            calls.Add(new IncomingCall(LocationOf(uri, Property(from, "selectionRange")), caller));
        }
    }

    private static string IncomingCallLine(IncomingCall call, SourceLines sources)
    {
        var line = $"{Place(call.Site)}: {call.Caller}";
        var source = call.Site.IsFile ? sources.Line(call.Site.Target, call.Site.Line) : null;

        return string.IsNullOrEmpty(source) ? line : $"{line}: {source}";
    }

    /// <summary>The callees' definitions: <c>path:line:col: kind name</c>, sorted and deduplicated; null when there are none.</summary>
    private static string? OutgoingCallLines(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var callees = result.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object)
            .Select(c => Property(c, "to"))
            .Select(to => (Site: LocationOf(StringProperty(to, "uri"), Property(to, "selectionRange")), Callee: $"{Kind(to)} {SymbolName(to)}"))
            .Distinct().ToList();

        if (callees.Count == 0)
        {
            return null;
        }

        return Limit(callees.OrderBy(c => c.Site.Target, StringComparer.Ordinal).ThenBy(c => c.Site.Line).ThenBy(c => c.Site.Character)
            .Select(c => $"{Place(c.Site)}: {c.Callee}").ToList());
    }

    private static string WithSource(Location location, SourceLines sources)
    {
        var source = location.IsFile ? sources.Line(location.Target, location.Line) : null;

        return string.IsNullOrEmpty(source) ? Place(location) : $"{Place(location)}: {source}";
    }

    private static string Place(Location location)
    {
        return $"{location.Target}:{location.Line + 1}:{location.Character + 1}";
    }

    /// <summary>The first <see cref="_MaxLines" /> lines, then <c>… &lt;n&gt; more</c> for the rest.</summary>
    private static string Limit(List<string> lines)
    {
        return Limit(lines, line => line);
    }

    /// <summary>
    ///     The first <see cref="_MaxLines" /> items, each formatted by <paramref name="format" />, then
    ///     <c>… &lt;n&gt; more</c> for the rest, which are never formatted.
    /// </summary>
    private static string Limit<T>(List<T> items, Func<T, string> format)
    {
        var shown = string.Join('\n', items.Take(_MaxLines).Select(format));

        return items.Count <= _MaxLines ? shown : shown + $"\n… {items.Count - _MaxLines} more";
    }

    private static Location LocationOf(string? uri, JsonElement range)
    {
        var path = LspUri.ToPath(uri);
        var start = Start(range);

        return new Location(path ?? uri ?? "", path is not null, start.Line, start.Character);
    }

    /// <summary>A URI's local path; any URI that is not a <c>file:</c> URI as it is.</summary>
    private static string Target(string? uri)
    {
        return LspUri.ToPath(uri) ?? uri ?? "";
    }

    private static JsonElement SymbolRange(JsonElement symbol)
    {
        return symbol.TryGetProperty("location", out var location) ? Property(location, "range") : Property(symbol, "range");
    }

    private static Position Start(JsonElement range)
    {
        return PositionOf(Property(range, "start"));
    }

    /// <summary>The 1-based last line of a range; an end at the start of a line ends on the line before.</summary>
    private static int EndLine(JsonElement range)
    {
        var start = Start(range);
        var end = PositionOf(Property(range, "end"));

        return end.Character == 0 && end.Line > start.Line ? end.Line : end.Line + 1;
    }

    private static Position PositionOf(JsonElement position)
    {
        return new Position(IntProperty(position, "line"), IntProperty(position, "character"));
    }

    private static string Kind(JsonElement symbol)
    {
        var kind = IntProperty(symbol, "kind");

        return kind >= 1 && kind <= _kinds.Length ? _kinds[kind - 1] : "symbol";
    }

    private static string SymbolName(JsonElement symbol)
    {
        return DisplayText.OneLine(StringProperty(symbol, "name") ?? "");
    }

    private static string Container(string? container)
    {
        return string.IsNullOrWhiteSpace(container) ? "" : $" (in {DisplayText.OneLine(container)})";
    }

    private static JsonElement Property(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    }

    private static string? StringProperty(JsonElement element, string name)
    {
        var value = Property(element, name);

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static int IntProperty(JsonElement element, string name)
    {
        var value = Property(element, name);

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
    }

    private static bool Has(AIFunctionArguments args, string name)
    {
        return args.TryGetValue(name, out var value) && value is not null and not JsonElement { ValueKind: JsonValueKind.Null };
    }

    /// <summary>
    ///     The column of <paramref name="symbol" /> on <paramref name="line" />: its first whole-word occurrence, else its
    ///     first occurrence; -1 when it does not occur.
    /// </summary>
    internal static int FindSymbol(string line, string symbol)
    {
        var first = -1;
        for (var i = line.IndexOf(symbol, StringComparison.Ordinal); i >= 0; i = line.IndexOf(symbol, i + 1, StringComparison.Ordinal))
        {
            if (first < 0)
            {
                first = i;
            }

            var end = i + symbol.Length;
            if ((i == 0 || !IsWordChar(line[i - 1])) && (end >= line.Length || !IsWordChar(line[end])))
            {
                return i;
            }
        }

        return first;

        static bool IsWordChar(char c)
        {
            return char.IsLetterOrDigit(c) || c == '_';
        }
    }

    /// <summary>
    ///     The file's lines, split at LSP's line breaks (CR LF, CR and LF); a final line break does not start another line.
    /// </summary>
    private static List<string> SplitLines(string text)
    {
        var lines = text.Split(["\r\n", "\r", "\n"], StringSplitOptions.None).ToList();
        if (lines.Count > 1 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    /// <summary>A 0-based LSP position (UTF-16 columns).</summary>
    private readonly record struct Position(int Line, int Character);

    /// <summary>An operation's server capability, and whether it takes a position.</summary>
    private sealed record Operation(string Capability, bool TakesPosition);

    /// <summary>A position checked against the file's text, or the <c>error:</c> line for the argument that is wrong.</summary>
    private sealed record PositionResult
    {
        private PositionResult(bool succeeded, Position position, string? error)
        {
            Succeeded = succeeded;
            Position = position;
            Error = error;
        }

        [MemberNotNullWhen(false, nameof(Error))]
        public bool Succeeded { get; }

        public Position Position { get; }

        public string? Error { get; }

        public static PositionResult Resolved(Position position)
        {
            return new PositionResult(succeeded: true, position, error: null);
        }

        public static PositionResult Failed(string error)
        {
            return new PositionResult(succeeded: false, default, error);
        }
    }

    /// <summary>A location: a local path (<see cref="IsFile" />) or another URI, and a 0-based position.</summary>
    private readonly record struct Location(string Target, bool IsFile, int Line, int Character);

    /// <summary>A call site of an incoming call, and the caller as <c>kind name</c>.</summary>
    private readonly record struct IncomingCall(Location Site, string Caller);

    /// <summary>An existing file's full path and the language server for it.</summary>
    private sealed record ServedFile(string Path, LspServerDefinition Server);

    /// <summary>
    ///     Source lines for result locations, each file read once per call; trimmed and cut at 200 characters. A canceled
    ///     call reads no further file.
    /// </summary>
    private sealed class SourceLines(CancellationToken cancellationToken)
    {
        private readonly Dictionary<string, List<string>?> _files = new(ProjectPaths.Comparer);

        public string? Line(string path, int line)
        {
            if (!_files.TryGetValue(path, out var lines))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    lines = SplitLines(File.ReadAllText(path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    lines = null;
                }

                _files[path] = lines;
            }

            if (lines is null || line < 0 || line >= lines.Count)
            {
                return null;
            }

            var text = lines[line].Trim();
            if (text.Length <= _MaxSourceChars)
            {
                return text;
            }

            var cut = char.IsHighSurrogate(text[_MaxSourceChars - 1]) ? _MaxSourceChars - 1 : _MaxSourceChars;

            return text[..cut] + "…";
        }
    }
}
