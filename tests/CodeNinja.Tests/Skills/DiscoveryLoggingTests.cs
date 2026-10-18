using System.Text.Json.Nodes;
using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Skills;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests.Skills;

/// <summary>
/// The classes that warn log with their own loggers: <see cref="SkillDiscovery"/> and <see cref="AgentTypeDiscovery"/>
/// log each discovery warning as a <c>skill-warning</c> or <c>agent-warning</c> event at once, or collect it for a later
/// <c>Log</c>; <see cref="SkillActivation"/> logs its body-size warning and also prints it when given a printer.
/// </summary>
public sealed class DiscoveryLoggingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-discovery-logging-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");

    private void WriteFile(string relative, string text)
    {
        var path = Path.Combine(Project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void SkillDiscovery_LogsEachWarningAtOnce_OrCollectsItForLater()
    {
        WriteFile(Path.Combine(".agents", "skills", "broken", "SKILL.md"), "no frontmatter");
        var sink = new Sink();
        var discovery = new SkillDiscovery(sink.LoggerFor<SkillDiscovery>());

        discovery.Discover(Project, userHomeOverride: Home);
        var logged = Assert.Single(sink.Events);
        Assert.Equal("skill-warning", logged.Kind);
        Assert.Contains("broken", logged.Fields["message"]!.GetValue<string>());

        var deferred = new List<string>();
        discovery.Discover(Project, userHomeOverride: Home, deferred: deferred);
        Assert.Single(sink.Events);
        Assert.Single(deferred);

        discovery.Log(deferred);
        Assert.Equal(2, sink.Events.Count);
    }

    [Fact]
    public void AgentTypeDiscovery_LogsDiscoveryAndReferenceWarnings_AtOnceOrLater()
    {
        WriteFile(Path.Combine(".agents", "agents", "broken.md"), "no frontmatter");
        WriteFile(Path.Combine(".agents", "agents", "reviewer.md"), "---\nname: reviewer\ndescription: Reviews.\ntools: [Nope]\n---\nReview.\n");
        var sink = new Sink();
        var discovery = new AgentTypeDiscovery(sink.LoggerFor<AgentTypeDiscovery>());

        var catalog = discovery.Discover(Project, null, Home, _ => null);
        Assert.Equal("agent-warning", Assert.Single(sink.Events).Kind);

        var deferred = new List<string>();
        discovery.WarnUnknownReferences(catalog, ["Read"], [], deferred);
        Assert.Single(sink.Events);
        Assert.Contains("Nope", Assert.Single(deferred));

        discovery.WarnUnknownReferences(catalog, ["Read"], []);
        Assert.Equal(2, sink.Events.Count);
        Assert.All(sink.Events, e => Assert.Equal("agent-warning", e.Kind));
    }

    [Fact]
    public async Task SkillActivation_LogsTheBodySizeWarning_AndPrintsItOnlyWithAPrinter()
    {
        WriteFile(Path.Combine(".agents", "skills", "big", "SKILL.md"), "---\nname: big\ndescription: Big.\n---\n" + new string('x', 50));
        var catalog = SkillCatalog.Discover(Project, userHomeOverride: Home);
        var sink = new Sink();
        var printed = new List<string>();

        await new SkillActivation(() => catalog, sink.LoggerFor<SkillActivation>(), () => 10, printed.Add).ActivateAsync("big", null, []);
        await new SkillActivation(() => catalog, sink.LoggerFor<SkillActivation>(), () => 10).ActivateAsync("big", null, []);

        Assert.Equal(2, sink.Events.Count);
        Assert.All(sink.Events, e => Assert.Equal("skill-warning", e.Kind));
        Assert.Equal(sink.Events[0].Fields["message"]!.GetValue<string>(), Assert.Single(printed));
    }

    private sealed class Sink : IDiagnosticsSink
    {
        public List<(string Kind, JsonObject Fields)> Events { get; } = [];
        public void Write(string kind, JsonObject fields) => Events.Add((kind, fields));
        public void Write(string kind, IDiagnosticFields fields) => Events.Add((kind, fields.ToJsonObject()));
    }
}
