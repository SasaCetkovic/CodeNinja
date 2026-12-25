using System.Buffers;
using System.Text;
using Microsoft.Win32.SafeHandles;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CodeNinja.Config;

// BodyStart counts characters for Split but bytes for ReadHeader. The offsets differ for multibyte text.
public readonly record struct FrontmatterSplit(FrontmatterStatus Status, string Header, long BodyStart);

public static class Frontmatter
{
    private const string _Delimiter = "---";
    private const int _ChunkBytes = 8192;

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

    // Decode one line at a time so invalid bytes in the body cannot invalidate a good header.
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

    private sealed class LineReader(SafeFileHandle handle, Encoding encoding) : IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(_ChunkBytes);
        private int _count;
        private bool _end;
        private long _fileOffset;
        private int _start;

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
