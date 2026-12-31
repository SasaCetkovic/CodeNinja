using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace CodeNinja.Cli;

internal sealed record VerifyProject(string Path, string Framework, string Assembly)
{
    internal string DebugOutput => VerifyInputs.Join(VerifyInputs.Parent(Path), $"bin/Debug/{Framework}");
    internal string DebugAssembly => VerifyInputs.Join(DebugOutput, Assembly + ".dll");
}

internal sealed class VerifyLayout(VerifyInputs scan)
{
    private const int _MaxDescriptors = 128;
    private static readonly UTF8Encoding _strictUtf8 = new(false, true);

    private static readonly string[] _ancestorFiles = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "Directory.Build.rsp", "MSBuild.rsp", "global.json"];
    private static readonly HashSet<string> _outputOverrides = new(StringComparer.OrdinalIgnoreCase)
    {
        "OutputPath", "BaseOutputPath", "IntermediateOutputPath", "BaseIntermediateOutputPath", "OutDir", "OutDirWasSpecified",
        "AppendTargetFrameworkToOutputPath", "AppendRuntimeIdentifierToOutputPath", "ArtifactsPath", "UseArtifactsOutput", "ArtifactsPivots",
        "RuntimeIdentifier", "RuntimeIdentifiers", "UseCurrentRuntimeIdentifier", "SelfContained", "PublishAot", "TargetName", "TargetExt", "TargetPath",
        "MSBuildProjectExtensionsPath", "TargetFrameworks", "DirectoryBuildPropsPath", "DirectoryBuildTargetsPath", "DirectoryPackagesPropsPath",
        "ImportDirectoryBuildProps", "ImportDirectoryBuildTargets", "ImportDirectoryPackagesProps"
    };
    private static readonly HashSet<string> _testOverrides = new(StringComparer.OrdinalIgnoreCase)
    {
        "RunSettingsFilePath", "TraceDataCollectorDirectoryPath", "TestingPlatformDotnetTestSupport", "TestingPlatformCommandLineArguments",
        "IsTestingPlatformApplication", "EnableMSTestRunner", "UseMicrosoftTestingPlatformRunner"
    };

    private readonly Dictionary<string, XDocument> _documents = new(StringComparer.Ordinal);
    private readonly HashSet<string> _parents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VerifyProject> _projects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _imports = new(StringComparer.Ordinal);
    private readonly HashSet<string> _readingProjects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _readingImports = new(StringComparer.Ordinal);

    internal static Task<IReadOnlyList<VerifyProject>> ReadAsync(VerifyInputs scan, string? solution) => new VerifyLayout(scan).ReadAsync(solution);

    internal XElement Definition(VerifyProject project) => _documents[project.Path].Root!;

    internal async Task<IReadOnlyList<VerifyProject>> ReadAsync(string? solution)
    {
        solution = (solution ?? FindSolution()).Replace(Path.DirectorySeparatorChar, '/');
        if (!IsSolution(solution) || !WorkingTreeSnapshots.SafeRelative(solution)) throw Unsupported("expect a checkout-relative .sln or .slnx file");
        RejectExternalAncestorFiles();
        await ReadAncestorsAsync(VerifyInputs.Parent(solution));
        var entries = await SolutionProjectsAsync(solution);
        if (entries.Length == 0) throw Unsupported("the solution has no SDK C# projects");
        foreach (var project in entries)
            await ReadProjectAsync(Resolve(VerifyInputs.Parent(solution), project));
        return _projects.Values.OrderBy(project => project.Path, StringComparer.Ordinal).ToArray();
    }

    private static bool IsSolution(string path) => Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx";

    private string FindSolution()
    {
        var candidates = scan.Children(string.Empty).Where(IsSolution).Take(2).ToArray();
        return candidates is [var solution] ? solution : throw Unsupported("specify the solution when the checkout does not contain exactly one top-level .sln or .slnx");
    }

    private async Task<string[]> SolutionProjectsAsync(string solution)
    {
        if (solution.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
            return ParseLegacySolution(_strictUtf8.GetString(await scan.ReadDescriptorAsync(solution)));

        var xml = await ReadXmlAsync(solution);
        var root = xml.Root;
        if (root is null || root.Name != "Solution" || root.HasAttributes) throw Unsupported("unsupported .slnx root");
        foreach (var entry in root.Descendants())
        {
            scan.Token.ThrowIfCancellationRequested();
            if (entry.Name == "Folder" && entry.Attributes().All(a => a.Name == "Name")) continue;
            if (entry.Name == "Project" && entry.Attribute("Path") != null && !entry.HasElements && entry.Attributes().All(a => a.Name is var n && (n == "Path" || n == "Id"))) continue;
            throw Unsupported(".slnx projects with non-default build configurations or unsupported entries");
        }
        return root.Descendants("Project").Select(e => (string)e.Attribute("Path")!).ToArray();
    }

    private static string[] ParseLegacySolution(string text)
    {
        const string folder = "{2150E333-8FDC-42A3-9474-1A3956D46DE8}";
        if (!text.TrimStart('\uFEFF', '\r', '\n').StartsWith("Microsoft Visual Studio Solution File, Format Version", StringComparison.Ordinal))
            throw Unsupported("invalid .sln header");
        var projects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var debugBuilds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Project(", StringComparison.Ordinal))
            {
                var pieces = line.Split('"');
                if (pieces is not ["Project(", var type, ") = ", _, ", ", var path, ", ", var id, ""])
                    throw Unsupported("invalid .sln project entry");
                if (!type.Equals(folder, StringComparison.OrdinalIgnoreCase) && (!Guid.TryParse(id, out _) || !projects.TryAdd(id, path)))
                    throw Unsupported("invalid or duplicate .sln project ID");
            }
            else if (line.Split(" = ", 2) is [var key, var value] && key.IndexOf(".Debug|", StringComparison.OrdinalIgnoreCase) is var i && i > 0)
            {
                if (!value.Equals("Debug|Any CPU", StringComparison.OrdinalIgnoreCase)) throw Unsupported(".sln Debug must target Debug|Any CPU");
                // A project may be enabled for x64 but unchecked for the default Any CPU build.
                if (key.AsSpan(i).Equals(".Debug|Any CPU.Build.0", StringComparison.OrdinalIgnoreCase)) debugBuilds.Add(key[..i]);
            }
        }
        if (!debugBuilds.SetEquals(projects.Keys)) throw Unsupported(".sln Debug must build every solution project");
        return projects.Values.ToArray();
    }

    private async Task ReadProjectAsync(string path)
    {
        scan.Token.ThrowIfCancellationRequested();
        if (_readingProjects.Contains(path)) throw Unsupported("cyclic ProjectReference entries");
        if (_projects.ContainsKey(path)) return;
        if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) throw Unsupported("only SDK C# projects are supported");
        _readingProjects.Add(path);
        var directory = VerifyInputs.Parent(path);
        await ReadAncestorsAsync(directory);
        var project = RequireMsBuildProject(await ReadXmlAsync(path));
        if ((string?)project.Attribute("Sdk") != "Microsoft.NET.Sdk") throw Unsupported($"unsupported .NET SDK on {path}");
        var framework = ReadProperty(project, "TargetFramework");
        if (framework is null || !IsFramework(framework)) throw Unsupported($"expect one literal modern .NET TargetFramework on {path}");
        var assembly = ReadProperty(project, "AssemblyName") ?? Path.GetFileNameWithoutExtension(path);
        if (!WorkingTreeSnapshots.SafeRelative(assembly) || assembly.Any(c => c is '$' or '@' or '%' or '*' or '?' or ';' or '/'))
            throw Unsupported($"unsupported assembly name on {path}");
        await ReadBuildElementsAsync(project, path, isProject: true);
        _projects.Add(path, new VerifyProject(path, framework, assembly));
        _readingProjects.Remove(path);
    }

    private static bool IsFramework(string framework) => framework.StartsWith("net", StringComparison.Ordinal) &&
        framework[3..].Split('.') is [var major, var minor] && major.Length > 0 && minor.Length > 0 && major.All(char.IsAsciiDigit) && minor.All(char.IsAsciiDigit);

    private static XElement RequireMsBuildProject(XDocument xml)
    {
        var root = xml.Root;
        if (root is null || root.Name.LocalName != "Project" || root.Name.NamespaceName is not ("" or "http://schemas.microsoft.com/developer/msbuild/2003"))
            throw Unsupported("invalid MSBuild XML root");
        return root;
    }

    private static string? ReadProperty(XElement root, string name)
    {
        var properties = Properties(root).Where(p => p.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (properties.Length == 0) return null;
        if (properties is [var property] && property.Parent is { } group && group.Parent == root && !property.HasAttributes && !property.HasElements && !group.HasAttributes)
            return property.Value.Trim();
        throw Unsupported($"expect a single unconditional {name} property");
    }

    private static IEnumerable<XElement> Properties(XElement root) => root.Descendants().Where(element => element.Parent?.Name.LocalName == "PropertyGroup");

    private async Task ReadBuildElementsAsync(XElement root, string path, bool isProject)
    {
        foreach (var property in Properties(root))
        {
            var name = property.Name.LocalName;
            if (_outputOverrides.Contains(name) || !isProject && (name.Equals("AssemblyName", StringComparison.OrdinalIgnoreCase) || name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase)))
                throw Unsupported($"unsupported build layout property {name} in {path}");
            if (IsVSTestName(name) || _testOverrides.Contains(name))
                throw Unsupported($"unsupported test runner property {name} in {path}");
        }
        foreach (var element in root.Descendants())
        {
            scan.Token.ThrowIfCancellationRequested();
            switch (element.Name.LocalName)
            {
                case "Sdk": throw Unsupported($"explicit SDK imports on {path}");
                case "Target" when ((string?)element.Attribute("Name"))?.Trim() is { } target && IsVSTestName(target.TrimStart('_')):
                    throw Unsupported($"unsupported test runner target {target} in {path}");
                case "UsingTask" when ((string?)element.Attribute("TaskName"))?.Split('.').Last().Trim() is { } task && IsVSTestName(task):
                    throw Unsupported($"unsupported test runner task {task} in {path}");
                case "ProjectReference" when ReferenceApplies(root, element):
                    await ReadProjectAsync(Resolve(VerifyInputs.Parent(path), (string?)element.Attribute("Include")));
                    break;
                case "Import":
                    if (element.Attribute("Sdk") != null) throw Unsupported($"explicit SDK imports on {path}");
                    await ReadImportAsync(Resolve(VerifyInputs.Parent(path), (string?)element.Attribute("Project")));
                    break;
            }
        }
    }

    private static bool IsVSTestName(string name) => name.StartsWith("VSTest", StringComparison.OrdinalIgnoreCase);

    private static bool ReferenceApplies(XElement root, XElement reference)
    {
        if (reference.Parent is not { } group || group.Name.LocalName != "ItemGroup" || group.Parent != root || reference.HasElements)
            throw Unsupported("non-standard ProjectReference declarations");
        return Applies(reference) && Applies(group);
    }

    private static bool Applies(XElement element) => (string?)element.Attribute("Condition") switch
    {
        null => true,
        "$([MSBuild]::IsOSPlatform('Windows'))" => OperatingSystem.IsWindows(),
        "!$([MSBuild]::IsOSPlatform('Windows'))" => !OperatingSystem.IsWindows(),
        _ => throw Unsupported("only literal, Windows-conditioned or unconditional project references are supported")
    };

    private async Task ReadImportAsync(string path)
    {
        if (_readingImports.Contains(path)) throw Unsupported("cyclic MSBuild imports");
        if (!_imports.Add(path)) return;
        _readingImports.Add(path);
        var root = RequireMsBuildProject(await ReadXmlAsync(path));
        if (root.HasAttributes) throw Unsupported($"unsupported MSBuild import {path}");
        await ReadBuildElementsAsync(root, path, isProject: false);
        _readingImports.Remove(path);
    }

    private void RejectExternalAncestorFiles()
    {
        // These implicit inputs can otherwise make an ordinary-looking project write elsewhere.
        for (var directory = Directory.GetParent(scan.Root); directory != null; directory = directory.Parent)
        {
            scan.Token.ThrowIfCancellationRequested();
            foreach (var name in _ancestorFiles)
                if (TurnNode.Inspect(Path.Combine(directory.FullName, name)) != null)
                    throw Unsupported("implicit build configuration outside the checkout");
        }
    }

    private async Task ReadAncestorsAsync(string path)
    {
        while (_parents.Add(path))
        {
            foreach (var name in _ancestorFiles)
            {
                var descriptor = VerifyInputs.Join(path, name);
                if (scan.Probe(descriptor) == null) continue;
                if (name.EndsWith(".rsp", StringComparison.OrdinalIgnoreCase)) throw Unsupported("MSBuild response files can redirect Debug outputs");
                if (name == "global.json") await CheckGlobalJsonAsync(descriptor);
                else await ReadImportAsync(descriptor);
            }
            if (path.Length == 0) break;
            path = VerifyInputs.Parent(path);
        }
    }

    private async Task CheckGlobalJsonAsync(string path)
    {
        var bytes = await scan.ReadDescriptorAsync(path);
        var json = bytes.AsMemory(bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0);
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw Unsupported($"invalid global.json in {path}");
            foreach (var section in document.RootElement.EnumerateObject())
            {
                if (!section.Name.Equals("test", StringComparison.OrdinalIgnoreCase) || section.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var option in section.Value.EnumerateObject())
                    if (option.Name.Equals("runner", StringComparison.OrdinalIgnoreCase) &&
                        (option.Value.ValueKind != JsonValueKind.String || !string.Equals(option.Value.GetString(), "VSTest", StringComparison.OrdinalIgnoreCase)))
                        throw Unsupported($"the test runner must be VSTest in {path}");
            }
        }
        catch (JsonException ex) { throw new IOException($"Invalid Verify JSON descriptor: {path}.", ex); }
    }

    private async Task<XDocument> ReadXmlAsync(string path)
    {
        if (_documents.TryGetValue(path, out var document)) return document;
        if (_documents.Count >= _MaxDescriptors) throw Unsupported("too many MSBuild descriptors");
        document = ParseXml(await scan.ReadDescriptorAsync(path), path);
        _documents.Add(path, document);
        return document;
    }

    internal static async Task CheckNuGetAsync(VerifyInputs scan, string path)
    {
        var document = ParseXml(await scan.ReadDescriptorAsync(path), path);
        if (document.Descendants().Any(e => e.HasElements && e.Name.LocalName.ToLowerInvariant() is ("packagesourcecredentials" or "apikeys")))
            throw Unsupported("NuGet.Config contains inline credentials; keep credentials outside the checkout");
    }

    private static XDocument ParseXml(byte[] bytes, string path)
    {
        using var buffer = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = VerifyInputs.DescriptorLimit });
        try { return XDocument.Load(reader); }
        catch (XmlException ex) { throw new IOException($"Invalid Verify XML descriptor: {path}.", ex); }
    }

    private static string Resolve(string directory, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(c => c is '$' or '@' or '%' or '*' or '?' or ';' or ':' || char.IsControl(c)))
            throw Unsupported("build layout references must be literal project-relative paths");
        var parts = path.Replace('\\', '/').Split('/');
        var start = 0;
        while (start < parts.Length && parts[start] is "." or "..")
        {
            if (parts[start++] == ".") continue;
            if (directory.Length == 0) throw Unsupported("external project references or MSBuild imports");
            directory = VerifyInputs.Parent(directory);
        }
        var resolved = VerifyInputs.Join(directory, string.Join('/', parts.AsSpan(start).ToArray()));
        if (start == parts.Length || !WorkingTreeSnapshots.SafeRelative(resolved)) throw Unsupported("unsafe project reference or MSBuild import");
        return resolved;
    }

    private static IOException Unsupported(string reason) => new($"Unsupported Verify layout: {reason}.");
}
