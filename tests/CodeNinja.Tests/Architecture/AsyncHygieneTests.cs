namespace CodeNinja.Tests.Architecture;

/// <summary>
/// Guards what CA2016 cannot: product code under <c>src/</c> never blocks on async work with
/// <c>.GetAwaiter().GetResult()</c> and never passes <c>CancellationToken.None</c>, so the application's shutdown token
/// and each session's lifetime token reach all of its async work (AD-17).
/// </summary>
public class AsyncHygieneTests
{
    private static readonly string[] Forbidden = [".GetAwaiter().GetResult()", "CancellationToken.None"];

    private static string SourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CodeNinja.slnx")))
                return Path.Combine(dir.FullName, "src");

        throw new InvalidOperationException("Could not find the repository root containing CodeNinja.slnx");
    }

    [Fact]
    public void ProductSources_NeitherBlockOnAsyncWork_NorPassCancellationTokenNone()
    {
        string src = SourceRoot();
        var files = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(src, path).Split(Path.DirectorySeparatorChar)
                .Any(part => part is "bin" or "obj"))
            .ToList();
        Assert.NotEmpty(files);

        var offenders = files
            .SelectMany(path => File.ReadLines(path).Select((line, index) => (path, line, number: index + 1)))
            .Where(hit => Forbidden.Any(text => hit.line.Contains(text, StringComparison.Ordinal)))
            .Select(hit => $"{Path.GetRelativePath(src, hit.path)}:{hit.number}: {hit.line.Trim()}")
            .ToList();

        Assert.True(offenders.Count == 0,
            "src/ blocks on async work or passes CancellationToken.None:" + Environment.NewLine
            + string.Join(Environment.NewLine, offenders));
    }
}
