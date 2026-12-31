using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Tools;

public sealed class ModeGateTests : IDisposable
{
    // The project is a folder of its own, so a path outside it stays inside this test's temp folder.
    private readonly string _temp = Directory.CreateTempSubdirectory("cn-gate-").FullName;
    private readonly string _root;
    private readonly string _sessionFolder;

    public ModeGateTests()
    {
        _root = Directory.CreateDirectory(Path.Combine(_temp, "project")).FullName;
        _sessionFolder = Path.Combine(_temp, "session");
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [Fact]
    public void ToolAllowListGatesExactNamesIncludingReadsAndPreservesModeAndDepth()
    {
        var names = new List<string> { "Read", "Write", "Agent" };
        var gate = new ModeGate(_root, delegationDepth: 1, allowedTools: names) { Mode = AgentMode.Ask };
        names.Add("Grep"); // Gate owns its immutable snapshot.
        Assert.Null(gate.Check(ReadTool.Create(), Args(("file_path", "x"))));
        Assert.NotNull(gate.Check(Custom(ToolAccess.Read, name: "read"), Args()));
        Assert.NotNull(gate.Check(Custom(ToolAccess.Read, name: "Grep"), Args()));
        Assert.NotNull(gate.Check(WriteTool.Create(), WriteArgs("x"))); // listed, but ask mode
        Assert.NotNull(gate.Check(Custom(ToolAccess.Read, name: "Agent"), Args())); // listed, but depth one
        var empty = new ModeGate(_root, allowedTools: []) { Mode = AgentMode.Edit };
        Assert.NotNull(empty.Check(ReadTool.Create(), Args()));
        Assert.Null(new ModeGate(_root).Check(ReadTool.Create(), Args()));
    }

    [Theory]
    [InlineData(AgentMode.Ask)]
    [InlineData(AgentMode.Plan)]
    [InlineData(AgentMode.Edit)]
    public void RequestInput_IsBlockedForTheRoot_AndAllowedForAChild_EvenWhenItsTypesToolsLeaveItOut(AgentMode mode)
    {
        var tool = RequestInputTool.Create((_, _) => Task.FromResult("answer"));
        var args = Args(("question", "Which port?"));

        Assert.Equal("tool call blocked: only sub-agents can call RequestInput; ask the user in your final answer instead",
            new ModeGate(_root) { Mode = mode }.Check(tool, args));
        // A typed root gate (never built today) still blocks it.
        Assert.Equal(RequestInputTool.RootBlockedResult, new ModeGate(_root, allowedTools: [RequestInputTool.Name]) { Mode = mode }.Check(tool, args));
        Assert.Null(new ModeGate(_root, delegationDepth: 1) { Mode = mode }.Check(tool, args));
        var typed = new ModeGate(_root, delegationDepth: 1, allowedTools: ["Read"]) { Mode = mode };
        Assert.Null(typed.Check(tool, args));
        Assert.Null(new ModeGate(_root, delegationDepth: 1, allowedTools: []) { Mode = mode }.Check(tool, args));
        // The exemption is for RequestInput alone.
        Assert.NotNull(typed.Check(Custom(ToolAccess.Read, name: "Glob"), Args()));
    }

    [Fact]
    public async Task RequestInput_RejectsABlankQuestion_WithoutAsking_AndIsAReadToolThatManagesItsOwnTimeout()
    {
        int asked = 0;
        var tool = RequestInputTool.Create((question, _) =>
        {
            asked++;
            return Task.FromResult("got " + question);
        });

        Assert.Equal("error: RequestInput question must be nonempty", await tool.InvokeAsync(Args(("question", " \n\t "))));
        Assert.Equal(0, asked);
        Assert.Equal("got Which port?", await tool.InvokeAsync(Args(("question", "Which port?"))));
        Assert.Equal(ToolAccess.Read, ToolFunction.GetAccess(tool));
        Assert.True(tool.ManagesOwnTimeout);
        Assert.Equal(RequestInputTool.Name, tool.Name);
        // Through the choke point, the root's call is blocked by the gate before the handler runs.
        Assert.Equal(RequestInputTool.RootBlockedResult, await InvokeThroughChokePoint(Gate(AgentMode.Edit), tool, Args(("question", "Which port?"))));
        Assert.Equal(1, asked);
    }

    [Theory]
    [InlineData(VerifyToolSettings.Live)]
    [InlineData(VerifyToolSettings.Snapshot)]
    public async Task VerifyRequiresEditMode_IncludingAfterAWakeCeilingChanges(string mode)
    {
        var verify = Custom(ToolAccess.Exec, name: "Verify");
        var settings = new Settings(Tools: new ToolSettings(Shell: "bash", Verify: new VerifyToolSettings(mode, "one.sln")));
        var gate = new ModeGate(_root, editScope: ["nothing/**"])
        {
            VerifyEnabled = HarnessPolicy.Resolve(settings, AgentMode.Edit).VerifyEnabled,
            ShellTool = "Bash",
            Mode = AgentMode.Edit
        };
        Assert.True(gate.HasVerifyAccess);
        Assert.Equal("ran", await InvokeThroughChokePoint(gate, verify, Args()));
        gate.Mode = AgentMode.Ask;
        Assert.Contains("ask mode", await InvokeThroughChokePoint(gate, verify, Args()));
        gate.Mode = AgentMode.Plan;
        Assert.Contains("plan mode", await InvokeThroughChokePoint(gate, verify, Args()));
    }

    [Fact]
    public void VerifyCannotExpandTrustHarnessOrNamedTypePermissions()
    {
        var verify = Custom(ToolAccess.Exec, name: "Verify");
        var disabled = new ModeGate(_root) { Mode = AgentMode.Edit, ShellTool = "Zsh" };
        var restricted = new ModeGate(_root) { Mode = AgentMode.Edit, ShellTool = "Zsh", VerifyEnabled = true, Restricted = true };
        var hidden = new ModeGate(_root) { Mode = AgentMode.Edit, ShellTool = "Zsh", VerifyEnabled = true, HarnessTools = new HashSet<string> { "Zsh" } };
        var shellHidden = new ModeGate(_root) { Mode = AgentMode.Edit, ShellTool = "Zsh", VerifyEnabled = true, HarnessTools = new HashSet<string> { "Read", "Verify" } };
        var typedVerifyOnly = new ModeGate(_root, allowedTools: ["Bash", "Verify"]) { Mode = AgentMode.Edit, ShellTool = "Zsh", VerifyEnabled = true };
        var typedShellOnly = new ModeGate(_root, allowedTools: ["Zsh"]) { Mode = AgentMode.Edit, ShellTool = "Zsh", VerifyEnabled = true };
        var typedBoth = new ModeGate(_root, allowedTools: ["Zsh", "Verify"]) { Mode = AgentMode.Edit, ShellTool = "Zsh", VerifyEnabled = true };

        foreach (var gate in new[] { disabled, restricted, hidden, shellHidden, typedVerifyOnly, typedShellOnly })
        {
            Assert.False(gate.HasVerifyAccess);
            Assert.NotNull(gate.Check(verify, Args()));
        }
        Assert.True(typedBoth.HasVerifyAccess);
        Assert.Null(typedBoth.Check(verify, Args()));
    }

    private ModeGate Gate(AgentMode mode) => new(_root) { Mode = mode };

    private static AIFunctionArguments Args(params (string Key, object? Value)[] pairs) =>
        new(pairs.ToDictionary(p => p.Key, p => p.Value));

    private static AIFunctionArguments WriteArgs(string path) => Args(("file_path", path), ("content", "x"));

    private static AIFunctionArguments BashArgs(string command) => Args(("command", command));

    private static AIFunctionArguments DeleteArgs(string path) => Args(("file_path", path));

    private static ToolFunction Custom(ToolAccess access, IReadOnlyList<string>? pathArgs = null, string name = "Custom") =>
        new(name, "custom", """{"type":"object"}""", access, (_, _) => Task.FromResult("ran"), pathArgs);

    /// <summary>A tool with no <c>cn.access</c> at all.</summary>
    private sealed class BareFunction : AIFunction
    {
        public override string Name => "Bare";
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>("ran");
    }

    private async Task<string> InvokeThroughChokePoint(ModeGate gate, AIFunction function, AIFunctionArguments args)
    {
        var invoker = new ToolInvoker(_sessionFolder, "s", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, gate);
        var context = new FunctionInvocationContext
        {
            Function = function,
            Arguments = args,
            CallContent = new FunctionCallContent("c1", function.Name, args)
        };
        return Assert.IsType<string>(await invoker.InvokeAsync(context, CancellationToken.None));
    }

    private static bool IsBlocked(string result) => result.StartsWith("tool call blocked", StringComparison.Ordinal);

    [Theory]
    [InlineData(AgentMode.Plan, ".agents/plans/")]
    [InlineData(AgentMode.Edit, "src/")]
    public void ChildWriteScopeMustAlsoSatisfyParentScopeAndPlanReporting(AgentMode mode, string folder)
    {
        var parent = new ModeGate(_root, editScope: [folder + "parent-*.md"]) { Mode = mode };
        var child = new ModeGate(_root, editScope: [folder + "*-child.md"],
            delegationDepth: 1, inheritedScopes: parent.WriteScopes) { Mode = mode };
        var allowed = WriteArgs(folder + "parent-child.md");
        Assert.Null(child.Check(WriteTool.Create(), allowed));
        Assert.NotNull(child.Check(WriteTool.Create(), WriteArgs(folder + "parent-other.md")));
        var outsideParent = WriteArgs(folder + "other-child.md");
        Assert.NotNull(child.Check(WriteTool.Create(), outsideParent));
        if (mode == AgentMode.Plan)
        {
            Assert.Equal(folder + "parent-child.md", child.PlanWritePath(WriteTool.Create(), allowed));
            Assert.Null(child.PlanWritePath(WriteTool.Create(), outsideParent));
        }
    }

    [Theory]
    [InlineData("Write")]
    [InlineData("Edit")]
    [InlineData("Delete")]
    [InlineData("Bash")]
    [InlineData("PowerShell")]
    public async Task Ask_MutatingCall_Blocked_FileUntouched(string tool)
    {
        string file = Path.Combine(_root, "x");
        File.WriteAllText(file, "keep");
        var (function, args) = tool switch
        {
            "Write" => (WriteTool.Create(), Args(("file_path", file), ("content", "changed"))),
            "Edit" => (EditTool.Create(), Args(("file_path", file), ("old_string", "keep"), ("new_string", "changed"))),
            "Delete" => (DeleteTool.Create(), DeleteArgs(file)),
            "Bash" => (new BashTool(_root, null).Create(), BashArgs("echo changed > x")),
            _ => (new PowerShellTool(_root, null).Create(), BashArgs("Remove-Item x"))
        };

        Assert.True(IsBlocked(await InvokeThroughChokePoint(Gate(AgentMode.Ask), function, args)));
        Assert.Equal("keep", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(AgentMode.Ask, "git log --format=\"%H;%s\"", true)]
    [InlineData(AgentMode.Ask, "ls\nrm -rf x", false)]
    [InlineData(AgentMode.Ask, "cat \"$(whoami)\"", false)]
    [InlineData(AgentMode.Ask, "ls `x`", false)]
    [InlineData(AgentMode.Ask, "lsof", false)]
    [InlineData(AgentMode.Ask, "rm x", false)]
    [InlineData(AgentMode.Ask, "ls; rm x", false)]
    [InlineData(AgentMode.Ask, "ls > f", false)]
    [InlineData(AgentMode.Plan, "git status", true)]
    [InlineData(AgentMode.Plan, "rm x", false)]
    [InlineData(AgentMode.Edit, "rm x", true)]
    public void Bash_OutsideEditMode_OnlyReadOnlyCommands(AgentMode mode, string command, bool allowed)
    {
        Assert.Equal(allowed, Gate(mode).Check(new BashTool(_root, null).Create(), BashArgs(command)) is null);
    }

    [Theory]
    [InlineData(AgentMode.Ask, "Get-Content 'a b.txt'", true)]
    [InlineData(AgentMode.Ask, "git log -1", true)]
    [InlineData(AgentMode.Plan, "get-childitem src", true)]
    [InlineData(AgentMode.Ask, "Remove-Item x", false)]
    [InlineData(AgentMode.Ask, "Get-Content (rm x)", false)]
    [InlineData(AgentMode.Plan, "Get-Content \"$(rm x)\"", false)]
    [InlineData(AgentMode.Plan, "ls\nrm x", false)]
    [InlineData(AgentMode.Ask, "git log --% '| Out-File injected.txt #'", false)]
    [InlineData(AgentMode.Edit, "Remove-Item x; $y = 1", true)]
    public void AskAndPlan_PowerShellNotReadOnly_Blocked_WithThePowerShellReason(AgentMode mode, string command, bool allowed)
    {
        string? error = Gate(mode).Check(new PowerShellTool(_root, null).Create(), BashArgs(command));

        if (allowed) Assert.Null(error);
        else Assert.Contains("PowerShell", error); // PowerShell's read-only rules, not Bash's
    }

    [Theory]
    [InlineData("git status", true)]
    [InlineData("git diff -- '*.cs'", true)]
    [InlineData("rg '(x|y){2}$'", true)]
    [InlineData("rg \\$name", true)]
    [InlineData("rg \"\\$name\"", true)]
    [InlineData("rg \"$name\"", false)]
    [InlineData("ls; rm x", false)]
    [InlineData("ls | sh", false)]
    [InlineData("ls > x", false)]
    [InlineData("ls `pwd`", false)]
    [InlineData("cat =(touch x)", false)]
    [InlineData("ls *(e:touch x:)", false)]
    [InlineData("cat ${~pattern}", false)]
    [InlineData("cat \"${(e)name}\"", false)]
    [InlineData("ls $[1+2]", false)]
    [InlineData("git push", false)]
    public void Zsh_AskAndPlanBlockShellExpansionsButEditAllowsThem(string command, bool readOnly)
    {
        var zsh = new ZshTool(_root, null).Create();
        foreach (var mode in new[] { AgentMode.Ask, AgentMode.Plan })
        {
            var error = Gate(mode).Check(zsh, BashArgs(command));
            if (readOnly) Assert.Null(error);
            else Assert.Contains("Zsh", error);
        }
        Assert.Null(Gate(AgentMode.Edit).Check(zsh, BashArgs(command)));
    }

    [Fact]
    public void ConfiguredShellPrefixes_UsedForThatShellOnly()
    {
        var gate = new ModeGate(_root, ["dotnet --info"], powerShellReadOnlyPrefixes: ["Get-Date"], zshReadOnlyPrefixes: ["print"]) { Mode = AgentMode.Ask };
        var zsh = new ZshTool(_root, null).Create();
        Assert.Null(gate.Check(zsh, BashArgs("print -r hello")));
        Assert.NotNull(gate.Check(zsh, BashArgs("ls")));
        Assert.NotNull(gate.Check(zsh, BashArgs("dotnet --info")));
        Assert.NotNull(gate.Check(zsh, BashArgs("Get-Date")));
        var powerShell = new PowerShellTool(_root, null).Create();
        var bash = new BashTool(_root, null).Create();

        Assert.Null(gate.Check(powerShell, BashArgs("get-date -Format o")));
        Assert.NotNull(gate.Check(powerShell, BashArgs("dotnet --info")));
        Assert.NotNull(gate.Check(powerShell, BashArgs("Get-Content a")));
        Assert.Null(gate.Check(bash, BashArgs("dotnet --info")));
        Assert.NotNull(gate.Check(bash, BashArgs("ls")));
        Assert.NotNull(gate.Check(bash, BashArgs("Get-Date")));
    }

    [Theory]
    [InlineData(".agents/plans/x.md", true)]
    [InlineData(".agents/plans/sub/x.md", true)]
    [InlineData("src/a.cs", false)]
    [InlineData(".agents/plans/../a.md", false)]
    [InlineData(".agents/plansx/a.md", false)]
    [InlineData(".agents/a.md", false)]
    [InlineData("../outside/.agents/plans/x.md", false)]
    public async Task Plan_WriteOutOfScope_Blocked_NotWritten(string relative, bool allowed)
    {
        string file = Path.Combine(_root, relative);

        string result = await InvokeThroughChokePoint(Gate(AgentMode.Plan), WriteTool.Create(), WriteArgs(file));

        Assert.Equal(!allowed, IsBlocked(result));
        Assert.Equal(allowed, File.Exists(Path.GetFullPath(file)));
    }

    [Fact]
    public async Task Plan_Delete_OnlyInPlanScope_AndNeverAPlanWrite()
    {
        string plan = Path.Combine(_root, ".agents", "plans", "x.md");
        string source = Path.Combine(_root, "src", "a.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(plan)!);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(plan, "plan");
        File.WriteAllText(source, "code");
        var gate = Gate(AgentMode.Plan);

        Assert.Null(gate.PlanWritePath(DeleteTool.Create(), DeleteArgs(plan)));
        Assert.True(IsBlocked(await InvokeThroughChokePoint(gate, DeleteTool.Create(), DeleteArgs(source))));
        Assert.True(File.Exists(source));
        Assert.False(IsBlocked(await InvokeThroughChokePoint(gate, DeleteTool.Create(), DeleteArgs(plan))));
        Assert.False(File.Exists(plan));
    }

    [Fact]
    public void Edit_WriteOutsideRoot_Blocked_NamingPath()
    {
        var gate = Gate(AgentMode.Edit);
        string outside = Path.Combine(_temp, "outside", "x");

        Assert.Contains(outside, gate.Check(WriteTool.Create(), WriteArgs(outside)));
        Assert.Contains(_root + "/../x", gate.Check(WriteTool.Create(), WriteArgs(_root + "/../x")));
        Assert.Contains(outside, gate.Check(DeleteTool.Create(), DeleteArgs(outside)));
        Assert.NotNull(gate.Check(WriteTool.Create(), Args(("content", "x"))));
        Assert.NotNull(gate.Check(WriteTool.Create(), WriteArgs("")));

        var child = new ModeGate(_root, editScope: ["src/**"], delegationDepth: 1, inheritedScopes: gate.WriteScopes) { Mode = AgentMode.Edit };
        Assert.Null(child.Check(DeleteTool.Create(), DeleteArgs(Path.Combine(_root, "src", "a.cs"))));
        Assert.NotNull(child.Check(DeleteTool.Create(), DeleteArgs(Path.Combine(_root, "docs", "a.md"))));
    }

    [Fact]
    public void Edit_ConfiguredScope_Restricts()
    {
        var gate = new ModeGate(_root, editScope: ["src/**", "*.md"]) { Mode = AgentMode.Edit };

        Assert.Null(gate.Check(WriteTool.Create(), WriteArgs(Path.Combine(_root, "src", "deep", "a.cs"))));
        Assert.Null(gate.Check(WriteTool.Create(), WriteArgs(Path.Combine(_root, "README.md"))));
        Assert.NotNull(gate.Check(WriteTool.Create(), WriteArgs(Path.Combine(_root, "docs", "a.md"))));
        Assert.NotNull(gate.Check(WriteTool.Create(), WriteArgs(Path.Combine(_root, "tests", "a.cs"))));

        // An empty scope allows no write at all; it is not the default "**".
        var none = new ModeGate(_root, editScope: []) { Mode = AgentMode.Edit };
        Assert.NotNull(none.Check(WriteTool.Create(), WriteArgs(Path.Combine(_root, "src", "deep", "a.cs"))));
    }

    [Theory]
    [InlineData(AgentMode.Ask, false)]
    [InlineData(AgentMode.Plan, false)]
    [InlineData(AgentMode.Edit, true)]
    public void UnknownMetadata_TreatedAsExec(AgentMode mode, bool allowed)
    {
        var gate = Gate(mode);
        string plansPath = Path.Combine(_root, ".agents", "plans", "x.md");

        foreach (var (function, args) in new (AIFunction, AIFunctionArguments)[]
                 {
                     (new BareFunction(), Args()),
                     (Custom(ToolAccess.Write), WriteArgs(plansPath)),
                     (Custom(ToolAccess.Exec), Args())
                 })
        {
            Assert.Equal(allowed, gate.Check(function, args) is null);
        }
    }

    [Fact]
    public void WriteTool_EveryPathArgMustBeInScope()
    {
        var tool = Custom(ToolAccess.Write, ["from", "to"]);
        var gate = Gate(AgentMode.Plan);

        Assert.Null(gate.Check(tool, Args(("from", ".agents/plans/a.md"), ("to", ".agents/plans/b.md"))));
        Assert.NotNull(gate.Check(tool, Args(("from", ".agents/plans/a.md"), ("to", "src/b.md"))));
    }

    [Fact]
    public void AdditionalDirectories_ExpandEditWritesOnly_AndRespectExplicitWriteScope()
    {
        string extra = Path.Combine(Path.GetDirectoryName(_root)!, "extra-dir");
        string siblingPrefix = Path.Combine(Path.GetDirectoryName(_root)!, "extra-dir-sibling");
        string inExtra = Path.Combine(extra, "a.cs");
        string inExtraPlan = Path.Combine(extra, ".agents", "plans", "p.md");
        string inSibling = Path.Combine(siblingPrefix, "b.cs");

        var gate = new ModeGate(_root, additionalDirectories: [extra]) { Mode = AgentMode.Edit };
        Assert.Null(gate.Check(WriteTool.Create(), WriteArgs(inExtra)));
        Assert.Null(gate.Check(EditTool.Create(), WriteArgs(inExtra)));
        Assert.Null(gate.Check(DeleteTool.Create(), WriteArgs(inExtra)));
        Assert.StartsWith("error:", gate.Check(WriteTool.Create(), WriteArgs(inSibling)));

        // Ask and plan modes still block writes in additional directories.
        gate.Mode = AgentMode.Ask;
        Assert.StartsWith("tool call blocked:", gate.Check(WriteTool.Create(), WriteArgs(inExtra)));
        gate.Mode = AgentMode.Plan;
        Assert.StartsWith("tool call blocked:", gate.Check(WriteTool.Create(), WriteArgs(inExtraPlan)));

        // Removing the directory revokes edit-mode writes immediately.
        gate.Mode = AgentMode.Edit;
        gate.SetAdditionalDirectories([]);
        Assert.StartsWith("error:", gate.Check(WriteTool.Create(), WriteArgs(inExtra)));

        // An explicit writeScope (such as a scoped sub-agent) stays confined to project-relative globs.
        var scoped = new ModeGate(_root, editScope: ["src/**"], additionalDirectories: [extra]) { Mode = AgentMode.Edit };
        Assert.Null(scoped.Check(WriteTool.Create(), WriteArgs(Path.Combine(_root, "src", "ok.cs"))));
        Assert.StartsWith("error:", scoped.Check(WriteTool.Create(), WriteArgs(inExtra)));
    }
}
