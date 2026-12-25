using System.Text;
using YamlDotNet.Core;

namespace CodeNinja.Config;

public static class DefinitionFiles
{
    public static void Walk(
        string root,
        string notDirectoryReason,
        Func<string, bool> include,
        Action<string> load,
        Action<string, string> warn)
    {
        new Walker(notDirectoryReason, include, load, warn).Walk(root);
    }

    private sealed class Walker(string notDirectoryReason, Func<string, bool> include, Action<string> load, Action<string, string> warn)
    {
        public void Walk(string root)
        {
            if (Children(root) is not { } children)
            {
                return;
            }

            foreach (var child in children)
            {
                Visit(child);
            }
        }

        private string[]? Children(string root)
        {
            try
            {
                var attributes = File.GetAttributes(root);

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return null;
                }

                if ((attributes & FileAttributes.Directory) == 0)
                {
                    throw new IOException(notDirectoryReason);
                }

                return Directory.GetFileSystemEntries(root).Order(StringComparer.Ordinal).ToArray();
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warn(root, ex.Message);
                return null;
            }
        }

        private void Visit(string child)
        {
            try
            {
                var attributes = File.GetAttributes(child);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if ((attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        Walk(child);
                    }
                }
                else if (include(child))
                {
                    load(child);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or YamlException or FormatException or DecoderFallbackException)
            {
                warn(child, ex.Message);
            }
        }
    }
}
