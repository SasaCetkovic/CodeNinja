using System.Text;
using YamlDotNet.Core;

namespace CodeNinja.Config;

/// <summary>
///     The walk that discovers definition files (skills, agent types) under a root: depth first, entries in ordinal
///     order, never following a directory link (a linked root included). A missing root is skipped silently; a root that
///     cannot be read, or is not a directory, and a file that fails to load are reported through <c>warn</c>, and the walk
///     goes on.
/// </summary>
public static class DefinitionFiles
{
    /// <param name="root">The folder to walk.</param>
    /// <param name="notDirectoryReason">The reason reported when <paramref name="root" /> is not a directory.</param>
    /// <param name="include">Which files to load, by path.</param>
    /// <param name="load">Loads one file; an I/O, YAML, format or decoding failure is reported for that file.</param>
    /// <param name="warn">Receives the path and reason of each failure.</param>
    public static void Walk(
        string root,
        string notDirectoryReason,
        Func<string, bool> include,
        Action<string> load,
        Action<string, string> warn)
    {
        new Walker(notDirectoryReason, include, load, warn).Walk(root);
    }

    /// <summary>One walk's callbacks, shared by every folder it visits.</summary>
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

        /// <summary>
        ///     The entries of <paramref name="root" /> in ordinal order; null when it is missing or a directory link, or when it
        ///     cannot be read or is not a directory, which is reported.
        /// </summary>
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

        /// <summary>Walks a child folder that is not a link, or loads a child file <c>include</c> accepts.</summary>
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or YamlException or FormatException
                                           or DecoderFallbackException)
            {
                warn(child, ex.Message);
            }
        }
    }
}
