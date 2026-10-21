using System.CodeDom.Compiler;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CodeNinja.Agents;
using CodeNinja.Cli;
using CodeNinja.Decisions;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests.Architecture;

/// <summary>
/// Loggers reach product code only through the constructors of classes (Conventions, Logging): no method, record
/// constructor, property, static field or delegate takes or holds an <see cref="ILogger"/>, <see cref="ILogger{T}"/> or
/// <see cref="ILoggerFactory"/>, apart from the source-generated <c>[LoggerMessage]</c> methods and their generated
/// members; no closure holds a logger and no delegate is made of a <c>[LoggerMessage]</c> method; a class holds a logger
/// only when it takes it in its constructor and is either registered in the container or one of the named products of a
/// registered factory; and no product code builds a <see cref="LoggerFactory"/>: the container's is the only one.
/// </summary>
public sealed class LoggerInjectionTests
{
    private const BindingFlags All =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Assembly Product = typeof(CodeNinja.Config.SettingsLoader).Assembly;

    /// <summary>The classes a registered factory builds with its injected logger.</summary>
    private static readonly Type[] FactoryProducts =
    [
        typeof(Repl), typeof(HookRunner), typeof(ToolInvoker), typeof(DecisionRunner), typeof(ProviderDiagnosticsChatClient),
        typeof(RepairChatClient), typeof(SkillActivation)
    ];

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(OpCode))
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    [Fact]
    public void ProductCode_TakesLoggersOnlyInClassConstructors()
    {
        var violations = Violations(DependencyScanner.ProductTypes(Product));

        Assert.True(violations.Count == 0,
            "Loggers reach product code only through class constructors:" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void LoggerFields_AreOnlyInRegisteredClassesAndFactoryProducts_ThatTakeThemInTheirConstructors()
    {
        var registered = new ServiceCollection().AddCodeNinja().Select(d => d.ImplementationType ?? d.ServiceType).ToHashSet();
        var allowed = registered.Concat(FactoryProducts).ToHashSet();

        var violations = HolderViolations(DependencyScanner.ProductTypes(Product), allowed);

        Assert.True(violations.Count == 0,
            "Loggers held where they may not be:" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void ProductCode_MakesNoDelegateOfALoggerMessage()
    {
        var violations = DependencyScanner.ProductTypes(Product).SelectMany(LoggerMessageDelegates).ToList();

        Assert.True(violations.Count == 0,
            "Delegates made of [LoggerMessage] methods carry a logger:" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void TheHolderAndDelegateChecks_FlagClosuresHelpersAndMethodGroups()
    {
        var fixtures = typeof(Fixtures.RegisteredHolder).Assembly.GetTypes().Where(t => t.Namespace == typeof(Fixtures.RegisteredHolder).Namespace).ToList();
        var holders = HolderViolations(fixtures, new HashSet<Type> { typeof(Fixtures.RegisteredHolder) });
        var delegates = fixtures.SelectMany(LoggerMessageDelegates).ToList();

        Assert.Contains(holders, v => v.Contains("<>c__DisplayClass", StringComparison.Ordinal) && v.EndsWith("a closure holds a logger", StringComparison.Ordinal));
        Assert.Contains(holders, v => v.StartsWith(typeof(Fixtures.UnregisteredHolder).FullName + ".", StringComparison.Ordinal));
        Assert.Contains(holders, v => v.StartsWith(typeof(Fixtures.NotFromItsConstructor).FullName + ".", StringComparison.Ordinal));
        Assert.Equal(3, holders.Count);
        Assert.Contains("MethodGroup", Assert.Single(delegates), StringComparison.Ordinal);
    }

    [Fact]
    public void ProductCode_NeverBuildsALoggerFactory()
    {
        var failures = new List<string>();
        var references = DependencyScanner.Scan(Product, failures, includeExternal: true).ToList();

        Assert.Empty(failures);
        Assert.Empty(references.Where(r => r.Target == typeof(LoggerFactory)).Select(r => $"{r.Source.FullName} ({r.Via})"));
    }

    [Fact]
    public void Violations_FlagEveryForbiddenCarrier_AndAllowClassConstructorsAndLoggerMessages()
    {
        var violations = Violations([typeof(Carriers), typeof(CarrierRecord), typeof(CarrierDelegate), typeof(Allowed), typeof(LoggerInjectionTestEvents)]);

        Assert.Equal(
            new[]
            {
                "Carriers.Log(logger)", "Carriers.Create(factory)", "Carriers.Run(log)", "Carriers.Logger (property)",
                "Carriers.Shared (static field)", "CarrierRecord..ctor(Logger)", "CarrierRecord.Logger (property)", "CarrierDelegate.Invoke(logger)"
            }.Order(StringComparer.Ordinal),
            violations.Select(v => v[(v.LastIndexOf('+') + 1)..]).Order(StringComparer.Ordinal));
    }

    private static List<string> Violations(IEnumerable<Type> types)
    {
        var violations = new List<string>();
        foreach (var type in types.Where(t => !IsGenerated(t)))
        {
            var name = type.FullName ?? type.Name;
            if (typeof(Delegate).IsAssignableFrom(type))
            {
                var invoke = type.GetMethod("Invoke")!;
                violations.AddRange(invoke.GetParameters().Where(p => CarriesLogger(p.ParameterType)).Select(p => $"{name}.Invoke({p.Name})"));

                continue;
            }

            // A record's constructor parameters are its properties; a struct is no class either.
            if (IsRecord(type) || type.IsValueType)
            {
                foreach (var constructor in type.GetConstructors(All))
                {
                    violations.AddRange(constructor.GetParameters().Where(p => CarriesLogger(p.ParameterType)).Select(p => $"{name}..ctor({p.Name})"));
                }
            }

            foreach (var method in type.GetMethods(All).Where(m => !m.IsSpecialName && !IsGenerated(m) && !m.IsDefined(typeof(LoggerMessageAttribute))))
            {
                violations.AddRange(method.GetParameters().Where(p => CarriesLogger(p.ParameterType)).Select(p => $"{name}.{method.Name}({p.Name})"));
            }

            violations.AddRange(type.GetProperties(All).Where(p => CarriesLogger(p.PropertyType)).Select(p => $"{name}.{p.Name} (property)"));
            violations.AddRange(type.GetFields(All).Where(f => f.IsStatic && !IsGenerated(f) && CarriesLogger(f.FieldType))
                .Select(f => $"{name}.{f.Name} (static field)"));
        }

        return violations;
    }

    /// <summary>
    ///     Types holding a logger field where they may not: a compiler-generated type (a closure), or a class that is not in
    ///     <paramref name="allowed" />, is nested, is a record, or takes no such logger in a constructor.
    /// </summary>
    private static List<string> HolderViolations(IEnumerable<Type> types, IReadOnlySet<Type> allowed)
    {
        var violations = new List<string>();
        foreach (var type in types)
        {
            foreach (var field in type.GetFields(All).Where(f => !f.IsStatic && CarriesLogger(f.FieldType)))
            {
                var name = $"{type.FullName}.{field.Name}";
                if (IsGenerated(type))
                {
                    violations.Add($"{name}: a closure holds a logger");
                }
                else if (type.IsNested || IsRecord(type) || !allowed.Contains(type))
                {
                    violations.Add($"{name}: neither registered nor a registered factory's product");
                }
                else if (!type.GetConstructors(All).Any(c => c.GetParameters().Any(p => field.FieldType.IsAssignableFrom(p.ParameterType))))
                {
                    violations.Add($"{name}: not from its constructor");
                }
            }
        }

        return violations;
    }

    /// <summary>Each <c>ldftn</c> or <c>ldvirtftn</c> in <paramref name="type" />'s methods of a <c>[LoggerMessage]</c> method.</summary>
    private static IEnumerable<string> LoggerMessageDelegates(Type type)
    {
        var typeArgs = type.IsGenericType ? type.GetGenericArguments() : null;
        foreach (var method in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)))
        {
            var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
            var il = method.GetMethodBody()?.GetILAsByteArray();
            if (il is null)
            {
                continue;
            }

            var i = 0;
            while (i < il.Length)
            {
                short value = il[i] == 0xFE && i + 1 < il.Length ? (short)(0xFE00 | il[i + 1]) : il[i];
                i += il[i] == 0xFE ? 2 : 1;
                var opCode = OpCodesByValue[value];
                if ((opCode == OpCodes.Ldftn || opCode == OpCodes.Ldvirtftn) &&
                    method.Module.ResolveMethod(BitConverter.ToInt32(il, i), typeArgs, methodArgs) is { } target && target.IsDefined(typeof(LoggerMessageAttribute)))
                {
                    yield return $"{type.FullName}.{method.Name} -> {target.DeclaringType?.Name}.{target.Name}";
                }

                i += opCode.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                    _ => 4
                };
            }
        }
    }

    /// <summary>A logger or factory type, or a type built from one (an array, <c>Action&lt;ILogger&gt;</c>, a delegate taking one).</summary>
    private static bool CarriesLogger(Type type)
    {
        if (type.IsByRef || type.IsArray || type.IsPointer)
        {
            return CarriesLogger(type.GetElementType()!);
        }

        if (type == typeof(ILogger) || type == typeof(ILoggerFactory) || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ILogger<>))
        {
            return true;
        }

        if (type.IsGenericType && type.GetGenericArguments().Any(CarriesLogger))
        {
            return true;
        }

        return typeof(Delegate).IsAssignableFrom(type) && type.GetMethod("Invoke") is { } invoke &&
               invoke.GetParameters().Any(p => !typeof(Delegate).IsAssignableFrom(p.ParameterType) && CarriesLogger(p.ParameterType));
    }

    private static bool IsRecord(Type type) => type.GetMethod("PrintMembers", All) is not null;

    private static bool IsGenerated(MemberInfo member) =>
        member.IsDefined(typeof(CompilerGeneratedAttribute)) || member.IsDefined(typeof(GeneratedCodeAttribute)) ||
        member.DeclaringType is { } declaring && IsGenerated(declaring);

    private sealed class Carriers(ILogger<Carriers> allowedInTheConstructor)
    {
        public static ILogger? Shared = null;

        public ILogger Logger => allowedInTheConstructor;

        public void Log(ILogger logger) => logger.LogInformation("x");
        public static void Create(ILoggerFactory factory) => factory.CreateLogger("x");
        public void Run(Action<ILogger> log) => log(allowedInTheConstructor);
    }

    private sealed record CarrierRecord(ILogger Logger);

    private delegate void CarrierDelegate(ILogger logger);

    private sealed class Allowed(ILogger<Allowed> logger)
    {
        private readonly ILogger<Allowed> _logger = logger;

        public void Run() => _logger.Ran();
    }
}

internal static partial class LoggerInjectionTestEvents
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "ran")]
    public static partial void Ran(this ILogger logger);
}
