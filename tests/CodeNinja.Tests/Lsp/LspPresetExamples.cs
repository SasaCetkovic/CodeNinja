using CodeNinja.Config;

namespace CodeNinja.Tests.Lsp;

internal static class LspPresetExamples
{
    public static string ReferencePath
    {
        get
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "CodeNinja.slnx"))) root = root.Parent;
            Assert.NotNull(root);
            return Path.Combine(root.FullName, "settings.default.jsonc");
        }
    }

    public static LspSettings Load()
    {
        var path = ReferencePath;
        // Each optional server has its own block comment. Leave examples and globs outside lsp alone.
        var lsp = SettingsLoader.LoadSettingsFile(path).Raw.GetProperty("lsp").GetRawText();
        var enabled = lsp.Replace("/*", "", StringComparison.Ordinal).Replace("*/", "", StringComparison.Ordinal);
        return SettingsLoader.ParseSettingsText(path, $$"""{"lsp": {{enabled}}}""").Lsp!;
    }
}
