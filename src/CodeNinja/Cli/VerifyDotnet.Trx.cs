using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using static CodeNinja.Cli.VerifyProcess;

namespace CodeNinja.Cli;

internal sealed partial class VerifyDotnet
{
    private static readonly XNamespace _trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    // This adapter deliberately does not evaluate arbitrary MSBuild properties or infer an expected
    // test count from however many log files happened to appear. Both supported solutions have one
    // test project, one literal TFM and direct references to xUnit and its VSTest adapter.
    private async Task<string> TestAssemblyAsync(CancellationToken cancellationToken)
    {
        string? assembly = null;
        foreach (var project in await VerifyManifest.ProjectsAsync(root, solution, cancellationToken))
        {
            var xml = await ReadXmlAsync(new FileInfo(project), 1 << 20, cancellationToken);
            var packages = xml.Descendants("PackageReference").Select(e => (string?)e.Attribute("Include")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!packages.Contains("Microsoft.NET.Test.Sdk") && !packages.Contains("xunit") && !packages.Contains("xunit.runner.visualstudio") &&
                !xml.Descendants("IsTestProject").Any(e => !string.Equals(e.Value, "false", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var frameworks = xml.Descendants("TargetFramework").Select(e => e.Value.Trim()).ToArray();
            if (assembly is not null || !packages.Contains("Microsoft.NET.Test.Sdk") || !packages.Contains("xunit") || !packages.Contains("xunit.runner.visualstudio") ||
                frameworks is not [var framework] || xml.Descendants("TargetFrameworks").Any() || xml.Descendants("AssemblyName").Any())
            {
                throw UnsupportedTests();
            }
            assembly = Path.Combine(Path.GetDirectoryName(project)!, "bin", "Debug", framework, Path.GetFileNameWithoutExtension(project) + ".dll");
        }
        return assembly ?? throw UnsupportedTests();
    }

    private static InvalidDataException UnsupportedTests() => new("Verify requires one single-target xUnit project using Microsoft.NET.Test.Sdk and xunit.runner.visualstudio");

    private static async Task<VerifyExecution> ReadResultsAsync(
        DirectoryInfo directory,
        string assembly,
        string? filter,
        ProcessRunResult run,
        CancellationToken cancellationToken)
    {
        try
        {
            directory.Refresh();
            if (directory.LinkTarget is not null || directory.EnumerateFiles("*.trx").Take(2).ToArray() is not [var file])
            {
                throw new InvalidDataException("expected exactly one new TRX file");
            }
            var xml = await ReadXmlAsync(file, 32 << 20, cancellationToken);
            return Evaluate(xml, assembly, filter, run);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or InvalidDataException or InvalidOperationException)
        {
            return new(false, $"invalid or missing TRX evidence: {Detail(ex.Message)}" + Diagnostics(run));
        }
    }

    private static async Task<XElement> ReadXmlAsync(FileInfo file, int maxBytes, CancellationToken cancellationToken)
    {
        if (!VerifyToolSettings.IsUnlinkedRegularFile(file.FullName) || file.Length <= 0 || file.Length > maxBytes)
        {
            throw new InvalidDataException("expected a regular, nonempty XML file within the size limit");
        }
        using var stream = file.OpenRead();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = maxBytes });
        var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
        return document.Root ?? throw new InvalidDataException("empty XML");
    }

    private static VerifyExecution Evaluate(XElement xml, string assembly, string? filter, ProcessRunResult run)
    {
        if (xml.Name != _trx + "TestRun")
        {
            throw new InvalidDataException("not a VSTest run");
        }
        var summary = xml.Elements(_trx + "ResultSummary").Single();
        var counters = summary.Elements(_trx + "Counters").Single();
        var passed = Count(counters, "passed");
        var failed = Count(counters, "failed");
        var executed = Count(counters, "executed");
        var total = Count(counters, "total");
        var skipped = total - executed;
        var counts = $"{passed} passed, {failed} failed, {skipped} skipped";
        if (executed > total || (long)passed + failed != executed)
        {
            throw new InvalidDataException("inconsistent counters");
        }
        if (executed == 0)
        {
            return new(false, $"no tests executed · {counts}" + Diagnostics(run));
        }

        var rows = xml.Elements(_trx + "Results").Single().Elements().ToArray();
        ValidateMethods(xml, rows, assembly, filter);
        if (rows.Length != total ||
            rows.Count(row => (string?)row.Attribute("outcome") == "Passed") != passed || rows.Count(row => (string?)row.Attribute("outcome") == "Failed") != failed ||
            rows.Count(row => (string?)row.Attribute("outcome") == "NotExecuted") != skipped)
        {
            throw new InvalidDataException("results do not match test definitions or counters");
        }

        var outcome = (string?)summary.Attribute("outcome");
        // VSTest can leave notExecuted at zero even when it records NotExecuted rows.
        var notExecuted = counters.Attribute("notExecuted") is null ? 0 : Count(counters, "notExecuted");
        var unexpected = counters.Attributes().Any(a => a.Name.LocalName is not ("total" or "executed" or "passed" or "failed" or "notExecuted") && a.Value != "0");
        if (failed == 0 && run.ExitCode == 0 && outcome is "Completed" or "Passed" && !unexpected && (notExecuted == 0 || notExecuted == skipped))
        {
            return new(true, counts);
        }
        var failure = rows.FirstOrDefault(row => (string?)row.Attribute("outcome") == "Failed");
        var detail = failure is null ? "" : Failure(failure);
        return new(false, $"{counts} · outcome {Detail(outcome ?? "unknown")} · exit code: {run.ExitCode}{detail}" + Diagnostics(run));
    }

    private static void ValidateMethods(XElement xml, XElement[] rows, string assembly, string? filter)
    {
        var definitions = xml.Elements(_trx + "TestDefinitions").Single().Elements(_trx + "UnitTest");
        var matches = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            var method = definition.Elements(_trx + "TestMethod").Single();
            if ((string?)method.Attribute("codeBase") is not { } path || !path.Replace('/', Path.DirectorySeparatorChar).Equals(assembly, StringComparison.OrdinalIgnoreCase) ||
                (string?)method.Attribute("adapterTypeName") is not { } adapter || !adapter.StartsWith("executor://xunit/", StringComparison.OrdinalIgnoreCase) ||
                (string?)definition.Attribute("id") is not { Length: > 0 } id)
            {
                throw new InvalidDataException("unexpected test assembly or adapter");
            }
            if (!matches.TryAdd(id, filter is null || MatchesFilter(method, filter)))
            {
                throw new InvalidDataException("ambiguous test definition");
            }
        }
        foreach (var row in rows)
        {
            if (row.Name != _trx + "UnitTestResult" || !matches.TryGetValue((string?)row.Attribute("testId") ?? string.Empty, out var matchesFilter))
            {
                throw new InvalidDataException("results do not match test definitions");
            }
            if (!matchesFilter && (string?)row.Attribute("outcome") != "NotExecuted")
            {
                throw new InvalidDataException("executed test method does not match the requested filter");
            }
        }
    }

    private static bool MatchesFilter(XElement method, string filter)
    {
        var className = (string?)method.Attribute("className");
        var name = (string?)method.Attribute("name");
        if (string.IsNullOrWhiteSpace(className) || string.IsNullOrWhiteSpace(name)) return false;

        // xUnit theory arguments and custom display names are not part of the VSTest FullyQualifiedName.
        var args = name.IndexOf('(');
        if (args >= 0) name = name[..args];
        if (string.IsNullOrWhiteSpace(name)) return false;
        var fqn = className + "." + name;
        const string equal = "FullyQualifiedName=";
        const string contains = "FullyQualifiedName~";
        if (filter.StartsWith(equal, StringComparison.Ordinal)) return fqn.Equals(filter[equal.Length..], StringComparison.OrdinalIgnoreCase);
        return filter.StartsWith(contains, StringComparison.Ordinal) && filter.Length > contains.Length && fqn.Contains(filter[contains.Length..], StringComparison.OrdinalIgnoreCase);
    }

    private static string Failure(XElement failure)
    {
        var error = failure.Element(_trx + "Output")?.Element(_trx + "ErrorInfo");
        var message = Detail((string?)failure.Attribute("testName") + ": " + error?.Element(_trx + "Message")?.Value);
        var stack = error?.Element(_trx + "StackTrace")?.Value;
        return "\n" + message + (stack is null ? "" : "\n" + Detail(stack));
    }

    private static int Count(XElement counters, string name) => int.TryParse((string?)counters.Attribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
        ? value : throw new InvalidDataException($"invalid {name} count");
}
