using System.Reflection;
using System.Reflection.Emit;
using CodeNinja.Search;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Architecture;

/// <summary>
/// Guards the component dependency graph of ARCHITECTURE-SPINE.md: every cross-component reference in the
/// compiled product assembly (signatures and IL method bodies) must be an edge the spine allows.
/// </summary>
public class NamespaceDependencyTests
{
    private const string Root = "(root)";

    // Every component of the spine. Per the spine, Root (Program) and Cli form the composition root and may reference all of them.
    private static readonly string[] AllComponents =
    [
        Root, "Cli", "Agents", "Session", "Providers", "Tools", "Hooks", "Skills", "CodeIntel", "Search", "Decisions", "Jev", "Mcp", "Lsp",
        "Config", "Prompts", "Enums", "Exceptions", "Utilities"
    ];

    // The shared leaves of the spine: every component may reference them, Config and Prompts included.
    private static readonly string[] SharedLeaves = ["Enums", "Exceptions", "Utilities"];

    /// <summary>
    /// The spine diagram and its rule bullets as data (ARCHITECTURE-SPINE.md is the source of truth). Arrows are
    /// non-transitive. Per the spine, Enums, Exceptions and Utilities are shared leaves every component may reference:
    /// Exceptions references only Utilities, and Enums and Utilities reference nothing. Config is a leaf every component
    /// except Prompts may reference, and Prompts (prompt files, shipped defaults embedded) is owned by Session, may be
    /// referenced only by Session and the composition root, and references only the shared leaves.
    /// </summary>
    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.Ordinal)
    {
        [Root] = AllComponents,
        ["Cli"] = AllComponents,
        ["Agents"] = ["Session", "Decisions", "Config", .. SharedLeaves],
        ["Session"] = ["Providers", "Tools", "Hooks", "Skills", "CodeIntel", "Prompts", "Config", .. SharedLeaves],
        ["Tools"] = ["CodeIntel", "Search", "Hooks", "Mcp", "Lsp", "Config", .. SharedLeaves],
        ["Search"] = ["Decisions", "CodeIntel", "Config", .. SharedLeaves],
        ["Hooks"] = ["Decisions", "Config", .. SharedLeaves],
        ["Skills"] = ["Decisions", "Config", .. SharedLeaves],
        ["Providers"] = ["Config", .. SharedLeaves],
        ["Decisions"] = ["Config", .. SharedLeaves],
        ["Jev"] = ["Decisions", "Config", .. SharedLeaves],
        ["CodeIntel"] = ["Config", .. SharedLeaves],
        ["Mcp"] = ["Config", .. SharedLeaves],
        ["Lsp"] = ["Search", "Config", .. SharedLeaves],
        ["Config"] = SharedLeaves,
        ["Prompts"] = SharedLeaves,
        ["Enums"] = [],
        ["Exceptions"] = ["Utilities"],
        ["Utilities"] = [],
    };

    private static readonly Assembly Product = typeof(Program).Assembly;

    [Fact]
    public void ProductAssembly_HasOnlySpineAllowedComponentEdges()
    {
        var failures = new List<string>();
        var violations = Violations(DependencyScanner.Scan(Product, failures).ToList());

        Assert.True(failures.Count == 0,
            "The scanner could not fully read some method bodies, so edges may be missing:" + Environment.NewLine +
            string.Join(Environment.NewLine, failures));
        Assert.True(violations.Count == 0,
            "Forbidden cross-component references (see ARCHITECTURE-SPINE.md):" + Environment.NewLine +
            string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Violations_FlagsForbiddenEdges_AndIgnoresAllowedOnes()
    {
        var references = new[]
        {
            new TypeReference(typeof(global::CodeNinja.Hooks.HookRunner), typeof(ToolInvoker), "body"),
            new TypeReference(typeof(global::CodeNinja.Providers.RepairChatClient), typeof(ToolInvoker), "field"),
            new TypeReference(typeof(TurnLoop), typeof(ToolInvoker), "field"),
            new TypeReference(typeof(global::CodeNinja.Cli.ITerminal), typeof(ITurnTerminal), "interface"),
            // The edges DW-3/16/24 removed must stay forbidden.
            new TypeReference(typeof(TurnLoop), typeof(global::CodeNinja.Cli.ITerminal), "field"),
            new TypeReference(typeof(global::CodeNinja.Hooks.HookRunner), typeof(DiagnosticsLog), "field"),
            new TypeReference(typeof(RipgrepRunner), typeof(ToolFunction), "body"),
            // The shared leaves reference no component but Utilities; the Exceptions -> CodeIntel edge stays cut.
            new TypeReference(typeof(global::CodeNinja.Utilities.DisplayText), typeof(global::CodeNinja.Config.Settings), "body"),
            new TypeReference(typeof(global::CodeNinja.Exceptions.CodeParserException), typeof(global::CodeNinja.CodeIntel.LanguageDefinition), "signature"),
            new TypeReference(typeof(global::CodeNinja.Exceptions.CodeParserException), typeof(global::CodeNinja.Utilities.DisplayText), "body"),
            new TypeReference(typeof(global::CodeNinja.Config.Settings), typeof(global::CodeNinja.Exceptions.SettingsValidationException), "body"),
        };

        var violations = Violations(references);

        Assert.Equal(7, violations.Count);
        Assert.Contains(violations, v => v.StartsWith("Utilities -> Config (", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("Exceptions -> CodeIntel (", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("Session -> Cli (", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("Hooks -> Session (", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("Search -> Tools (", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("Hooks -> Tools (", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("Providers -> Tools (", StringComparison.Ordinal));
    }

    // The decision seam (AD-10): the decision points and their services reference Decisions and never an engine, and
    // Jev, today's only engine, implements Decisions' interfaces. Synthetic edges, so a widened Allowed entry fails even
    // while the product has no such edge.
    [Fact]
    public void Violations_FlagsTheDecisionPointsToJev_AndAllowsThemAndJevToReferenceDecisions()
    {
        var jev = typeof(global::CodeNinja.Jev.JevClient);
        var decisions = typeof(global::CodeNinja.Decisions.IDecisionRunner);
        Type[] points =
        [
            typeof(SearchRerankPoint), typeof(global::CodeNinja.Agents.SubagentRoutePoint),
            typeof(global::CodeNinja.Hooks.AskBrakePoint), typeof(global::CodeNinja.Skills.SkillHintPoint),
            typeof(global::CodeNinja.Agents.ClaudeDialogPoint), typeof(global::CodeNinja.Agents.AgyDialogPoint),
            typeof(global::CodeNinja.Agents.InputEscalatePoint), typeof(global::CodeNinja.Agents.InputReplyPoint)
        ];

        var toJev = Violations(points.Select(p => new TypeReference(p, jev, "body")));

        Assert.Equal(["Agents -> Jev", "Hooks -> Jev", "Search -> Jev", "Skills -> Jev"], toJev.Select(v => v[..v.IndexOf(" (", StringComparison.Ordinal)]));
        Assert.Empty(Violations(points.Select(p => new TypeReference(p, decisions, "signature"))
            .Append(new TypeReference(jev, typeof(global::CodeNinja.Decisions.IDecisionEngine), "interface"))));
        Assert.Contains(Violations([new TypeReference(decisions, jev, "body")]), v => v.StartsWith("Decisions -> Jev (", StringComparison.Ordinal));
    }

    // DW-54: the Prompts rules of the spine (Prompts references no component but the shared leaves, not even Config;
    // only Session and the composition root may reference Prompts) are pinned with synthetic edges, so a widened Allowed
    // entry fails even while the product code happens not to contain that edge.
    [Fact]
    public void Violations_FlagsPromptsToAnyComponent_AndNonOwnersToPrompts()
    {
        var prompts = typeof(global::CodeNinja.Prompts.PromptVariants);
        var representatives = Representatives();

        var allOthers = AllComponents.Except(["Prompts", .. SharedLeaves], StringComparer.Ordinal).ToList();
        var allNonOwners = AllComponents.Except([Root, "Cli", "Session", "Prompts"], StringComparer.Ordinal).ToList();

        // A component with no product type yet (e.g. an empty Jev folder) cannot be an edge endpoint, so its rule is
        // checked against the Allowed map directly; once it gains a type, the synthetic-edge path below covers it.
        var empty = allOthers.Where(c => !representatives.ContainsKey(c)).ToList();
        Assert.All(empty, c => Assert.False(IsAllowed("Prompts", c), $"Prompts -> {c} must be forbidden"));
        Assert.All(empty.Intersect(allNonOwners), c => Assert.False(IsAllowed(c, "Prompts"), $"{c} -> Prompts must be forbidden"));

        var others = allOthers.Except(empty).ToList();
        var nonOwners = allNonOwners.Except(empty).ToList();
        Assert.Contains(Root, others);
        Assert.Contains("Config", others);
        Assert.NotEmpty(nonOwners);

        var outgoing = Violations(others.Select(c => new TypeReference(prompts, representatives[c], "body")));
        var incoming = Violations(nonOwners.Select(c => new TypeReference(representatives[c], prompts, "body")));

        Assert.All(others, c => Assert.Contains(outgoing, v => v.StartsWith($"Prompts -> {c} (", StringComparison.Ordinal)));
        Assert.Equal(others.Count, outgoing.Count);
        Assert.All(nonOwners, c => Assert.Contains(incoming, v => v.StartsWith($"{c} -> Prompts (", StringComparison.Ordinal)));
        Assert.Equal(nonOwners.Count, incoming.Count);

        // Prompts may reference the shared leaves (its exceptions live in Exceptions).
        Assert.Empty(Violations(SharedLeaves.Select(c => new TypeReference(prompts, representatives[c], "body"))));
    }

    // The shared-leaf rules of the spine (Enums and Utilities reference no component, Exceptions references only
    // Utilities) are pinned with synthetic edges, like DW-54's, so a widened Allowed entry fails even without such an edge
    // in the product.
    [Theory]
    [InlineData("Enums")]
    [InlineData("Utilities")]
    [InlineData("Exceptions", "Utilities")]
    public void Violations_FlagsSharedLeavesToAnyComponentButTheirOwnTargets(string leaf, params string[] allowedTargets)
    {
        var representatives = Representatives();
        var forbidden = AllComponents.Except([leaf, .. allowedTargets], StringComparer.Ordinal).ToList();
        Assert.All(forbidden, c => Assert.False(IsAllowed(leaf, c), $"{leaf} -> {c} must be forbidden"));

        var present = forbidden.Where(representatives.ContainsKey).ToList();
        Assert.Contains(Root, present);
        var violations = Violations(present.Select(c => new TypeReference(representatives[leaf], representatives[c], "body")));

        Assert.All(present, c => Assert.Contains(violations, v => v.StartsWith($"{leaf} -> {c} (", StringComparison.Ordinal)));
        Assert.Equal(present.Count, violations.Count);
        Assert.Empty(Violations(allowedTargets.Select(c => new TypeReference(representatives[leaf], representatives[c], "body"))));
    }

    [Fact]
    public void Allowed_LetsEveryOtherComponentReferenceEverySharedLeaf()
    {
        var others = AllComponents.Except(SharedLeaves, StringComparer.Ordinal).ToList();

        Assert.All(others, c => Assert.All(SharedLeaves, leaf => Assert.True(IsAllowed(c, leaf), $"{c} -> {leaf} must be allowed")));
    }

    [Fact]
    public void Violations_AllowsSessionAndCompositionRootToReferencePrompts()
    {
        var prompts = typeof(global::CodeNinja.Prompts.PromptVariants);
        var references = new[]
        {
            new TypeReference(typeof(TurnLoop), prompts, "body"),
            new TypeReference(typeof(Program), prompts, "body"),
            new TypeReference(typeof(global::CodeNinja.Cli.ITerminal), prompts, "body"),
        };

        Assert.Empty(Violations(references));
    }

    private static List<string> Violations(IEnumerable<TypeReference> references) =>
        references
            .Select(r => (Source: ComponentOf(r.Source), Target: ComponentOf(r.Target), r))
            .Where(e => e.Source != e.Target && !IsAllowed(e.Source, e.Target))
            .GroupBy(e => (e.Source, e.Target))
            .OrderBy(g => g.Key.Source, StringComparer.Ordinal).ThenBy(g => g.Key.Target, StringComparer.Ordinal)
            .Select(g =>
            {
                var sample = g.First().r;
                return $"{g.Key.Source} -> {g.Key.Target} ({sample.Source.FullName} -> {sample.Target.FullName}, {sample.Via})";
            })
            .ToList();

    [Fact]
    public void ProductAssembly_HasOnlyKnownComponents()
    {
        var unknown = DependencyScanner.ProductTypes(Product)
            .Select(ComponentOf)
            .Where(c => !Allowed.ContainsKey(c))
            .Distinct()
            .ToList();

        Assert.True(unknown.Count == 0,
            "Components missing from the spine map: " + string.Join(", ", unknown));
    }

    [Fact]
    public void Scanner_DetectsInterfaceEdge_CliToSession()
    {
        // ITerminal extends Session's ITurnTerminal: an interface reference Cli -> Session.
        var references = DependencyScanner.Scan(Product).ToList();

        Assert.Contains(references, r =>
            r.Source == typeof(global::CodeNinja.Cli.ITerminal) && r.Target == typeof(ITurnTerminal) && ComponentOf(r.Source) == "Cli"
            && ComponentOf(r.Target) == "Session" && r.Via == "interface");
    }

    [Fact]
    public void Scanner_DetectsBodyOnlyEdge_ToolsToSearch()
    {
        // GrepTool.BuildArguments(AIFunctionArguments) : List<string> mentions no Search type in its signature,
        // but its body calls RipgrepRunner.BuildBaseArguments.
        var method = typeof(GrepTool).GetMethod("BuildArguments", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var signature = DependencyScanner.SignatureTypes(method).ToList();
        var body = DependencyScanner.BodyTypes(method).ToList();

        Assert.DoesNotContain(signature, t => ComponentOf(t) == "Search");
        Assert.Contains(typeof(RipgrepRunner), body);
    }

    [Fact]
    public void Scanner_AttributesAsyncStateMachineBodyToOuterComponent()
    {
        // GrepTool.ExecuteAsync's RipgrepRunner.RunAsync call lives in a compiler-generated state machine.
        var references = DependencyScanner.Scan(Product).ToList();

        Assert.Contains(references, r =>
            r.Source.DeclaringType == typeof(GrepTool) && r.Target == typeof(RipgrepRunner) && r.Via == "body"
            && ComponentOf(r.Source) == "Tools");
    }

    [Fact]
    public void ProductAssembly_ConfinesTreeSitterToCodeIntel()
    {
        var failures = new List<string>();
        var references = DependencyScanner.Scan(Product, failures, includeExternal: true).ToList();
        Assert.Empty(failures);
        var bindingReferences = references.Where(r => IsTreeSitterReference(r)).ToList();
        Assert.NotEmpty(bindingReferences);
        Assert.Empty(BindingViolations(bindingReferences));
    }

    // Only the composition root composes with the container; every other component takes plain constructor parameters.
    [Fact]
    public void ProductAssembly_ConfinesDependencyInjectionToTheCompositionRoot()
    {
        var failures = new List<string>();
        var references = DependencyScanner.Scan(Product, failures, includeExternal: true).ToList();
        Assert.Empty(failures);
        var containerReferences = references.Where(IsContainerReference).ToList();
        Assert.NotEmpty(containerReferences);
        Assert.Empty(containerReferences
            .Where(r => ComponentOf(r.Source) is not (Root or "Cli"))
            .Select(r => $"{ComponentOf(r.Source)} -> {r.Target.FullName} ({r.Source.FullName}, {r.Via})"));
    }

    private static bool IsContainerReference(TypeReference reference) =>
        reference.Target.Assembly.GetName().Name?.StartsWith("Microsoft.Extensions.DependencyInjection", StringComparison.Ordinal) == true;

    // Only the composition root configures logging (AddLogging, its filters and providers); every other component logs
    // through Microsoft.Extensions.Logging.Abstractions, and Session's providers implement its interfaces.
    [Fact]
    public void ProductAssembly_ConfinesLoggingImplementationToTheCompositionRoot()
    {
        var failures = new List<string>();
        var references = DependencyScanner.Scan(Product, failures, includeExternal: true).ToList();
        Assert.Empty(failures);
        var loggingReferences = references.Where(r => r.Target.Assembly.GetName().Name == "Microsoft.Extensions.Logging").ToList();
        Assert.NotEmpty(loggingReferences);
        Assert.Empty(loggingReferences
            .Where(r => ComponentOf(r.Source) is not (Root or "Cli"))
            .Select(r => $"{ComponentOf(r.Source)} -> {r.Target.FullName} ({r.Source.FullName}, {r.Via})"));
    }

    [Fact]
    public void Scanner_DetectsExternalBindingInSignaturesAndMethodBodies()
    {
        var references = DependencyScanner.Scan(typeof(BindingScannerFixture).Assembly, includeExternal: true)
            .Where(r => r.Source == typeof(BindingScannerFixture)).ToList();
        Assert.Contains(references, r => r.Target == typeof(TreeSitter.Node) && r.Via == "signature");
        Assert.Contains(references, r => r.Target == typeof(TreeSitter.Parser) && r.Via == "body");
        Assert.NotEmpty(BindingViolations(references));
        Assert.Empty(BindingViolations([new TypeReference(typeof(CodeNinja.CodeIntel.CodeParser), typeof(TreeSitter.Parser), "body")]));
    }

    private static IEnumerable<TypeReference> BindingViolations(IEnumerable<TypeReference> references) =>
        references.Where(r => IsTreeSitterReference(r) && ComponentOf(r.Source) != "CodeIntel");

    private static bool IsTreeSitterReference(TypeReference reference) =>
        reference.Target.Namespace is "TreeSitter" || reference.Target.Namespace?.StartsWith("TreeSitter.", StringComparison.Ordinal) == true;

    private sealed class BindingScannerFixture
    {
        public TreeSitter.Node Echo(TreeSitter.Node node) => node;
        public void BodyOnly() { _ = new TreeSitter.Parser(); }
    }

    // One top-level product type per component, the first by full name, as the endpoint of synthetic edges.
    private static Dictionary<string, Type> Representatives() =>
        DependencyScanner.ProductTypes(Product)
            .Where(t => t.DeclaringType is null)
            .GroupBy(ComponentOf)
            .ToDictionary(g => g.Key, g => g.OrderBy(t => t.FullName, StringComparer.Ordinal).First(), StringComparer.Ordinal);

    private static bool IsAllowed(string source, string target) =>
        Allowed.TryGetValue(source, out var targets) && targets.Contains(target, StringComparer.Ordinal);

    /// <summary>
    /// Component = second namespace segment of the outermost declaring type (nested and compiler-generated
    /// types belong to their outer type); the bare <c>CodeNinja</c> namespace is the root.
    /// </summary>
    private static string ComponentOf(Type type)
    {
        var outer = type;
        while (outer.DeclaringType is not null)
        {
            outer = outer.DeclaringType;
        }

        var parts = (outer.Namespace ?? string.Empty).Split('.');
        return parts.Length < 2 ? Root : parts[1];
    }
}

/// <summary>
/// One reference from a product type to another product type.
/// </summary>
internal sealed record TypeReference(Type Source, Type Target, string Via);

/// <summary>
/// Reflection + IL-token scanner: collects every product type referenced by a product type's base type,
/// interfaces, generic constraints, attributes, fields, properties, events, method/constructor signatures,
/// locals and method-body tokens (resolved through <see cref="Module.ResolveMember(int, Type[], Type[])"/>).
/// </summary>
internal static class DependencyScanner
{
    private const BindingFlags All =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(OpCode))
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    /// <summary>
    /// Product types that belong to a <c>CodeNinja</c> namespace (types with a null namespace, such as
    /// top-level compiler-generated helpers and anonymous types, are skipped as sources).
    /// </summary>
    public static IEnumerable<Type> ProductTypes(Assembly assembly) =>
        assembly.GetTypes().Where(t => IsProductType(t, assembly));

    /// <param name="failures">Receives one line per method body part that could not be decoded or resolved.</param>
    public static IEnumerable<TypeReference> Scan(Assembly assembly, List<string>? failures = null,
        bool includeExternal = false)
    {
        foreach (var type in ProductTypes(assembly))
        {
            foreach (var (target, via) in TypeLevel(type, failures))
            {
                foreach (var t in Unwrap(target).Where(t => (includeExternal || IsProductType(t, assembly)) && t != type))
                {
                    yield return new TypeReference(type, t, via);
                }
            }
        }
    }

    /// <summary>
    /// Types mentioned by a method's or constructor's signature (return, parameters, generic arguments and
    /// constraints, attributes).
    /// </summary>
    public static IEnumerable<Type> SignatureTypes(MethodBase method)
    {
        var raw = new List<Type>();
        if (method is MethodInfo mi)
        {
            raw.Add(mi.ReturnType);
            raw.AddRange(mi.ReturnParameter.GetCustomAttributesData().Select(a => a.AttributeType));
        }

        foreach (var p in method.GetParameters())
        {
            raw.Add(p.ParameterType);
            raw.AddRange(AttributeTypes(p.GetCustomAttributesData()));
        }

        if (method.IsGenericMethodDefinition)
        {
            foreach (var g in method.GetGenericArguments())
            {
                raw.AddRange(g.GetGenericParameterConstraints());
            }
        }

        raw.AddRange(AttributeTypes(method.GetCustomAttributesData()));
        return raw.SelectMany(Unwrap);
    }

    /// <summary>
    /// Types mentioned in a method body: local variable types, catch-clause types and every type/method/field
    /// token in the IL. Anything that cannot be read is reported to <paramref name="failures"/>, never skipped silently.
    /// </summary>
    public static IEnumerable<Type> BodyTypes(MethodBase method, List<string>? failures = null)
    {
        MethodBody? body;
        try
        {
            body = method.GetMethodBody();
        }
        catch (Exception ex)
        {
            failures?.Add($"{Describe(method)}: GetMethodBody failed: {ex.Message}");
            yield break;
        }

        if (body is null)
        {
            yield break;
        }

        foreach (var local in body.LocalVariables)
        {
            foreach (var t in Unwrap(local.LocalType))
            {
                yield return t;
            }
        }

        foreach (var clause in body.ExceptionHandlingClauses)
        {
            if (clause.Flags == ExceptionHandlingClauseOptions.Clause && clause.CatchType is not null)
            {
                foreach (var t in Unwrap(clause.CatchType))
                {
                    yield return t;
                }
            }
        }

        var il = body.GetILAsByteArray();
        if (il is null)
        {
            yield break;
        }

        var typeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var module = method.Module;

        var i = 0;
        while (i < il.Length)
        {
            short value = il[i] == 0xFE && i + 1 < il.Length ? (short)(0xFE00 | il[i + 1]) : il[i];
            i += il[i] == 0xFE ? 2 : 1;
            if (!OpCodesByValue.TryGetValue(value, out var opCode))
            {
                // Cannot continue decoding safely; report instead of silently dropping the rest of the body.
                failures?.Add($"{Describe(method)}: unknown opcode 0x{(ushort)value:X4} at IL offset {i}");
                yield break;
            }

            switch (opCode.OperandType)
            {
                case OperandType.InlineType:
                case OperandType.InlineTok:
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                    var token = BitConverter.ToInt32(il, i);
                    foreach (var t in ResolveToken(method, module, token, typeArgs, methodArgs, failures))
                    {
                        yield return t;
                    }

                    i += 4;
                    break;
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    i += 1;
                    break;
                case OperandType.InlineVar:
                    i += 2;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    i += 8;
                    break;
                case OperandType.InlineSwitch:
                    var count = BitConverter.ToInt32(il, i);
                    i += 4 + 4 * count;
                    break;
                default: // InlineBrTarget, InlineI, InlineSig, InlineString, ShortInlineR
                    i += 4;
                    break;
            }
        }
    }

    private static IEnumerable<(Type Target, string Via)> TypeLevel(Type type, List<string>? failures)
    {
        if (type.BaseType is not null)
        {
            yield return (type.BaseType, "base");
        }

        foreach (var i in type.GetInterfaces())
        {
            yield return (i, "interface");
        }

        if (type.IsGenericTypeDefinition)
        {
            foreach (var c in type.GetGenericArguments().SelectMany(g => g.GetGenericParameterConstraints()))
            {
                yield return (c, "constraint");
            }
        }

        foreach (var a in AttributeTypes(type.GetCustomAttributesData()))
        {
            yield return (a, "attribute");
        }

        foreach (var f in type.GetFields(All))
        {
            yield return (f.FieldType, "field");
            foreach (var a in AttributeTypes(f.GetCustomAttributesData()))
            {
                yield return (a, "attribute");
            }
        }

        foreach (var p in type.GetProperties(All))
        {
            yield return (p.PropertyType, "property");
            foreach (var ip in p.GetIndexParameters())
            {
                yield return (ip.ParameterType, "property");
            }

            foreach (var a in AttributeTypes(p.GetCustomAttributesData()))
            {
                yield return (a, "attribute");
            }
        }

        foreach (var e in type.GetEvents(All))
        {
            if (e.EventHandlerType is not null)
            {
                yield return (e.EventHandlerType, "event");
            }
        }

        var methods = type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All));
        foreach (var m in methods)
        {
            foreach (var t in SignatureTypes(m))
            {
                yield return (t, "signature");
            }

            foreach (var t in BodyTypes(m, failures))
            {
                yield return (t, "body");
            }
        }
    }

    private static IEnumerable<Type> ResolveToken(
        MethodBase method, Module module, int token, Type[]? typeArgs, Type[]? methodArgs, List<string>? failures)
    {
        MemberInfo? member;
        try
        {
            member = module.ResolveMember(token, typeArgs, methodArgs);
        }
        catch (Exception ex)
        {
            failures?.Add($"{Describe(method)}: cannot resolve token 0x{token:X8}: {ex.Message}");
            yield break;
        }

        var raw = new List<Type>();
        switch (member)
        {
            case Type t:
                raw.Add(t);
                break;
            case MethodBase mb:
                if (mb.DeclaringType is not null)
                {
                    raw.Add(mb.DeclaringType);
                }

                if (mb is MethodInfo mi)
                {
                    raw.Add(mi.ReturnType);
                    if (mi.IsGenericMethod)
                    {
                        raw.AddRange(mi.GetGenericArguments());
                    }
                }

                raw.AddRange(mb.GetParameters().Select(p => p.ParameterType));
                break;
            case FieldInfo fi:
                if (fi.DeclaringType is not null)
                {
                    raw.Add(fi.DeclaringType);
                }

                raw.Add(fi.FieldType);
                break;
        }

        foreach (var t in raw.SelectMany(Unwrap))
        {
            yield return t;
        }
    }

    private static string Describe(MethodBase method) => $"{method.DeclaringType?.FullName}.{method}";

    private static IEnumerable<Type> AttributeTypes(IEnumerable<CustomAttributeData> attributes)
    {
        foreach (var a in attributes)
        {
            yield return a.AttributeType;
            foreach (var arg in a.ConstructorArguments.Concat(a.NamedArguments.Select(n => n.TypedValue)))
            {
                if (arg.Value is Type t)
                {
                    yield return t;
                }
            }
        }
    }

    /// <summary>
    /// Unwraps arrays, pointers, by-refs and generic instantiations into the types they mention; generic
    /// parameters are dropped (their constraints are scanned where they are declared).
    /// </summary>
    private static IEnumerable<Type> Unwrap(Type type)
    {
        if (type.IsGenericParameter)
        {
            yield break;
        }

        if (type.HasElementType)
        {
            foreach (var t in Unwrap(type.GetElementType()!))
            {
                yield return t;
            }

            yield break;
        }

        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            yield return type.GetGenericTypeDefinition();
            foreach (var t in type.GetGenericArguments().SelectMany(Unwrap))
            {
                yield return t;
            }

            yield break;
        }

        yield return type;
    }

    private static bool IsProductType(Type type, Assembly assembly)
    {
        if (type.Assembly != assembly)
        {
            return false;
        }

        var outer = type;
        while (outer.DeclaringType is not null)
        {
            outer = outer.DeclaringType;
        }

        var ns = outer.Namespace;
        return ns is not null && (ns == "CodeNinja" || ns.StartsWith("CodeNinja.", StringComparison.Ordinal));
    }
}
