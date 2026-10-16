using System.Reflection;
using CodeNinja.Cli;
using CodeNinja.Tests.Cli;

namespace CodeNinja.Tests.Architecture;

/// <summary>
/// Guards the <c>SequentialCli</c> rule of <see cref="SequentialCliCollection"/>: every test class that drives
/// <see cref="Program"/> (its <c>Main</c> or <c>RunAsync</c>) or its command line (<see cref="CommandLineBuilder"/>,
/// <see cref="SessionCommand"/>), or isolates the user environment through
/// <see cref="ProgramHarness"/> or <see cref="HermeticUserConfig"/>, carries <c>[Collection("SequentialCli")]</c>.
/// Outside the collection such a test runs beside the parallel tests and can read the developer's own
/// <c>~/.claude</c> hooks and user settings, or leak its environment into other tests (DW-154, DW-161, DW-178).
/// </summary>
public class SequentialCliMembershipTests
{
    private static readonly Assembly Tests = typeof(SequentialCliMembershipTests).Assembly;

    /// <summary>Referencing any of these from a test class requires the collection.</summary>
    private static readonly Type[] Triggers =
        [typeof(Program), typeof(CommandLineBuilder), typeof(SessionCommand), typeof(ProgramHarness), typeof(HermeticUserConfig)];

    /// <summary>
    /// Test classes that name <see cref="Program"/> without driving it, with the reason. A new entry needs the same
    /// kind of reason: the class touches no <c>Program</c> member and no process-wide state.
    /// </summary>
    private static readonly Dictionary<Type, string> Exempt = new()
    {
        [typeof(NamespaceDependencyTests)] = "uses typeof(Program).Assembly only, to find the product assembly",
    };

    [Fact]
    public void TestClassesThatDriveProgram_AreInTheSequentialCliCollection()
    {
        var failures = new List<string>();
        var references = DependencyScanner.Scan(Tests, failures, includeExternal: true).ToList();
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));

        var offenders = references
            .Where(r => Triggers.Contains(r.Target))
            .Select(r => Outer(r.Source))
            .Distinct()
            .Where(IsTestClass)
            .Where(t => t != typeof(SequentialCliMembershipTests)) // names the trigger types without using them
            .Where(t => !Exempt.ContainsKey(t))
            .Where(t => !IsSequentialCli(t))
            .Select(t => t.FullName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0,
            "Test classes that drive Program, its command line, ProgramHarness or HermeticUserConfig outside [Collection(\"SequentialCli\")]:"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [Fact]
    public void ExemptClasses_StillExist_AndDoNotUseTheHelpers()
    {
        // An exemption outlives its reason silently otherwise: each exempt class must still be a test class, and must
        // not have started using the harness or the hermetic helper since.
        var references = DependencyScanner.Scan(Tests, includeExternal: true).ToList();
        foreach (var (type, reason) in Exempt)
        {
            Assert.True(IsTestClass(type), $"{type.FullName} is exempt ({reason}) but is no longer a test class");
            Assert.DoesNotContain(references, r => Outer(r.Source) == type
                && (r.Target == typeof(ProgramHarness) || r.Target == typeof(HermeticUserConfig)));
        }
    }

    [Fact]
    public void Scanner_SeesProgramMainCall_AndCollectionAttribute()
    {
        // Pins the detection path: a body call to Program.Main is a reference to Program, and the attribute check
        // reads the collection name.
        var references = DependencyScanner.Scan(Tests, includeExternal: true)
            .Where(r => r.Source == typeof(MembershipFixture)).ToList();
        Assert.Contains(references, r => r.Target == typeof(Program) && r.Via == "body");
        Assert.False(IsSequentialCli(typeof(MembershipFixture)));
        Assert.True(IsSequentialCli(typeof(CommandLineTests)));
    }

    private sealed class MembershipFixture
    {
        public Task<int> Run() => Program.Main(["--version"]);
    }

    private static Type Outer(Type type)
    {
        var outer = type;
        while (outer.DeclaringType is not null)
        {
            outer = outer.DeclaringType;
        }

        return outer;
    }

    private static bool IsTestClass(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Any(m => m.IsDefined(typeof(FactAttribute), inherit: true));

    // xunit 2's CollectionAttribute keeps its name private, so it is read from the attribute data
    private static bool IsSequentialCli(Type type) =>
        type.GetCustomAttributesData().Any(a => a.AttributeType == typeof(CollectionAttribute)
            && a.ConstructorArguments.Count == 1 && a.ConstructorArguments[0].Value is "SequentialCli");
}
