using System.CommandLine;

namespace CodeNinja.Cli;

public static class CommandLineBuilder
{
    public static RootCommand BuildRootCommand(Action<string> onExecute)
    {
        var rootCommand = new RootCommand("CodeNinja CLI coding agent for .NET 10");

        rootCommand.SetAction(parseResult =>
        {
            var resolver = new ProjectRootResolver();
            string projectRoot = resolver.ResolveProjectRoot();
            onExecute(projectRoot);
            return 0;
        });

        return rootCommand;
    }
}
