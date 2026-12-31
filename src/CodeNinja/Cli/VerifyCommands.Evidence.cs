using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace CodeNinja.Cli;

internal sealed partial class VerifyCommands
{
    private readonly record struct Counts(int Passed, int Failures, int Errors, int Skipped)
    {
        internal Counts Add(Counts other) => new(Passed + other.Passed, Failures + other.Failures, Errors + other.Errors, Skipped + other.Skipped);
    }

    private static Counts Summary(string line)
    {
        if (line.Split(' ') is not ["codeninja-tests:", var passed, var failed, var skipped] ||
            !passed.StartsWith("passed=", StringComparison.Ordinal) || !failed.StartsWith("failed=", StringComparison.Ordinal) || !skipped.StartsWith("skipped=", StringComparison.Ordinal))
            throw new InvalidDataException("expected codeninja-tests: passed=N failed=N skipped=N");
        return new Counts(Number(passed[7..]), Number(failed[7..]), 0, Number(skipped[8..]));
    }

    private static int Number(string text) => text.All(char.IsAsciiDigit) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
        ? value : throw new InvalidDataException("expected a nonnegative test count");

    private static async Task<Counts> JUnitAsync(string path, string directoryId, CancellationToken cancellationToken)
    {
        const int maxBytes = 4 << 20;
        var directory = Path.GetDirectoryName(path)!;
        if (!SameDirectory(directory, directoryId) || TurnNode.Inspect(path) is not { Regular: true, Size: > 0 and <= maxBytes } node)
            throw new InvalidDataException("expected a new, unlinked JUnit XML file of at most 4 MiB");
        var data = new byte[(int)node.Size];
        using (var stream = OpenFile(path, node))
        {
            await stream.ReadExactlyAsync(data, cancellationToken);
            if (stream.ReadByte() != -1 || !SameDirectory(directory, directoryId) || TurnNode.Inspect(path) != node)
                throw new InvalidDataException("JUnit report changed during observation");
        }
        using var buffer = new MemoryStream(data);
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = maxBytes });
        var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
        var root = document.Root ?? throw new InvalidDataException("empty JUnit document");
        if (root.Name != "testsuites" && root.Name != "testsuite") throw InvalidJUnit();
        return Suite(root, 0, cancellationToken);
    }

    // Accept a conservative JUnit subset. Counters, where supplied, must agree with the
    // actual outcomes below each suite; missing, hidden or novel outcome forms never imply a pass.
    private static Counts Suite(XElement suite, int depth, CancellationToken cancellationToken)
    {
        if (depth > 16 || suite.Attributes().Any(a => a.Name.Namespace != XNamespace.None || a.Name.LocalName is not
            ("name" or "timestamp" or "hostname" or "time" or "id" or "package" or "file" or "tests" or "failures" or "errors" or "skipped" or "passed" or "disabled")))
            throw InvalidJUnit();
        var counts = new Counts();
        foreach (var child in Children(suite))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (child.Name == "testsuite") counts = counts.Add(Suite(child, depth + 1, cancellationToken));
            else if (suite.Name == "testsuite" && child.Name == "testcase") counts = counts.Add(Case(child));
            else ValidateMetadata(child);
        }
        Check("tests", counts.Passed + counts.Failures + counts.Errors + counts.Skipped);
        Check("passed", counts.Passed);
        Check("failures", counts.Failures);
        Check("errors", counts.Errors);
        Check("skipped", counts.Skipped);
        Check("disabled", 0);
        return counts;

        void Check(string name, int observed)
        {
            if (suite.Attribute(name) is { } count && Number(count.Value) != observed)
                throw new InvalidDataException($"JUnit {name} count does not match test cases");
        }
    }

    private static Counts Case(XElement test)
    {
        if (string.IsNullOrWhiteSpace((string?)test.Attribute("name")) || test.Attributes().Any(a => a.Name.Namespace != XNamespace.None ||
            a.Name.LocalName is not ("name" or "classname" or "time" or "file" or "line" or "url" or "assertions"))) throw InvalidJUnit();
        Counts? outcome = null;
        foreach (var child in Children(test))
        {
            if (child.Name == "failure" || child.Name == "error" || child.Name == "skipped")
            {
                if (outcome is not null || child.HasElements) throw InvalidJUnit();
                outcome = child.Name == "failure" ? new(0, 1, 0, 0) : child.Name == "error" ? new(0, 0, 1, 0) : new(0, 0, 0, 1);
            }
            else ValidateMetadata(child);
        }
        return outcome ?? new Counts(1, 0, 0, 0);
    }

    private static IEnumerable<XElement> Children(XElement element)
    {
        foreach (var node in element.Nodes())
        {
            if (node is XElement child) yield return child;
            else if (node is not XComment && !(node is XText text && string.IsNullOrWhiteSpace(text.Value))) throw InvalidJUnit();
        }
    }

    private static void ValidateMetadata(XElement element)
    {
        if ((element.Name == "system-out" || element.Name == "system-err") && !element.HasElements) return;
        if (element.Name == "properties" && Children(element).All(p => p.Name == "property" && !p.HasElements)) return;
        throw InvalidJUnit();
    }

    private static InvalidDataException InvalidJUnit() => new("unsupported or inconsistent JUnit structure");
}
