using System.Buffers;
using System.Text;
using Microsoft.Win32.SafeHandles;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CodeNinja.Config;

/// <summary>Whether a text starts with a complete frontmatter block.</summary>
public enum FrontmatterStatus
{
    /// <summary>The block opens and closes.</summary>
    Found,

    /// <summary>The first line is not <c>---</c>.</summary>
    Missing,

    /// <summary>The block opens, but no line closes it.</summary>
    Unclosed
}

/// <summary>
///     A split text: the header lines joined by <c>\n</c>, and where the body starts (a character offset for
///     <see cref="Frontmatter.Split" />, a byte offset for <see cref="Frontmatter.ReadHeader" />). Only
///     <see cref="FrontmatterStatus.Found" /> carries a header.
/// </summary>
public readonly record struct FrontmatterSplit(FrontmatterStatus Status, string Header, long BodyStart);

/// <summary>
///     The YAML frontmatter of skill files and agent definitions (B6): the first line is <c>---</c> (after any
///     byte order marks), and the next line that is exactly <c>---</c> closes the block. A line ends at <c>\n</c>, and one
///     <c>\r</c> before it belongs to the line break.
/// </summary>
public static class Frontmatter
{
    private const string _Delimiter = "---";
    private const int _ChunkBytes = 8192;

    /// <summary>Splits <paramref name="text" /> into its frontmatter header and body.</summary>
    public static FrontmatterSplit Split(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var position = 0;

        if (NextLine(text, ref position)?.TrimStart('\uFEFF') != _Delimiter)
        {
            return new FrontmatterSplit(FrontmatterStatus.Missing, string.Empty, 0);
        }

        var header = new StringBuilder();
        while (NextLine(text, ref position) is { } line)
        {
            if (line == _Delimiter)
            {
                return new FrontmatterSplit(FrontmatterStatus.Found, header.ToString(), position);
            }

            header.Append(line).Append('\n');
        }

        return new FrontmatterSplit(FrontmatterStatus.Unclosed, string.Empty, 0);
    }

    /// <summary>
    ///     Reads the file at <paramref name="path" /> only through the closing delimiter, decoding each header line on its own
    ///     with <paramref name="encoding" />; the body is never read or decoded.
    /// </summary>
    /// <exception cref="DecoderFallbackException">A header line is not valid in a throwing <paramref name="encoding" />.</exception>
    public static FrontmatterSplit ReadHeader(string path, Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(encoding);
        using var handle = File.OpenHandle(path);
        var reader = new LineReader(handle, encoding);
        try
        {
            if (reader.Next()?.TrimStart('\uFEFF') != _Delimiter)
            {
                return new FrontmatterSplit(FrontmatterStatus.Missing, string.Empty, 0);
            }

            var header = new StringBuilder();
            while (reader.Next() is { } line)
            {
                if (line == _Delimiter)
                {
                    return new FrontmatterSplit(FrontmatterStatus.Found, header.ToString(), reader.Consumed);
                }

                header.Append(line).Append('\n');
            }

            return new FrontmatterSplit(FrontmatterStatus.Unclosed, string.Empty, 0);
        }
        finally
        {
            reader.Dispose();
        }
    }

    /// <summary>The header as one YAML mapping.</summary>
    /// <exception cref="YamlException">The header is not valid YAML.</exception>
    /// <exception cref="FormatException">The header is not exactly one YAML document holding a mapping.</exception>
    public static YamlMappingNode Mapping(string header)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(header));

        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode mapping)
        {
            throw new FormatException("frontmatter must be a YAML mapping");
        }

        return mapping;
    }

    private static string? NextLine(string text, ref int position)
    {
        if (position >= text.Length)
        {
            return null;
        }

        var end = text.IndexOf('\n', position);
        if (end < 0)
        {
            end = text.Length;
        }

        var line = text[position..end];
        position = end < text.Length ? end + 1 : end;

        return line.EndsWith('\r') ? line[..^1] : line;
    }

    /// <summary>Reads lines from a file handle in chunks, without a stream buffer and without reading past what it needs.</summary>
    private sealed class LineReader(SafeFileHandle handle, Encoding encoding) : IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(_ChunkBytes);
        private int _count;
        private bool _end;
        private long _fileOffset;
        private int _start;

        /// <summary>The byte offset just after the last line returned.</summary>
        public long Consumed { get; private set; }

        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }

        public string? Next()
        {
            var scanned = 0;
            while (true)
            {
                var newline = _buffer.AsSpan(_start + scanned, _count - _start - scanned).IndexOf((byte)'\n');
                if (newline >= 0)
                {
                    var length = scanned + newline;
                    var line = Decode(_buffer.AsSpan(_start, length));
                    _start += length + 1;
                    Consumed += length + 1;

                    return line;
                }

                scanned = _count - _start;
                if (_end)
                {
                    if (scanned == 0)
                    {
                        return null;
                    }

                    var last = Decode(_buffer.AsSpan(_start, scanned));
                    _start = _count;
                    Consumed += scanned;

                    return last;
                }

                Fill();
            }
        }

        private string Decode(ReadOnlySpan<byte> line)
        {
            if (line.Length > 0 && line[^1] == '\r')
            {
                line = line[..^1];
            }

            return encoding.GetString(line);
        }

        private void Fill()
        {
            // Keep the unfinished line at the front, growing the buffer when that line fills it.
            var pending = _count - _start;
            if (_start > 0)
            {
                _buffer.AsSpan(_start, pending).CopyTo(_buffer);
                _start = 0;
                _count = pending;
            }

            if (_count == _buffer.Length)
            {
                var larger = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
                _buffer.AsSpan(0, _count).CopyTo(larger);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = larger;
            }

            var read = RandomAccess.Read(handle, _buffer.AsSpan(_count), _fileOffset);
            if (read == 0)
            {
                _end = true;
            }

            _count += read;
            _fileOffset += read;
        }
    }
}

/// <summary>
///     The walk that discovers definition files (skills, agent types) under a root (B6): depth first, entries in ordinal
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
        string[] children;
        try
        {
            var attributes = File.GetAttributes(root);

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return;
            }

            if ((attributes & FileAttributes.Directory) == 0)
            {
                throw new IOException(notDirectoryReason);
            }

            children = Directory.GetFileSystemEntries(root).Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn(root, ex.Message);

            return;
        }

        foreach (var child in children)
        {
            try
            {
                var attributes = File.GetAttributes(child);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if ((attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        Walk(child, notDirectoryReason, include, load, warn);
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
