using System.Collections.Generic;

namespace SharpCompress.Common.Tar.Headers;

/// <summary>
/// The parts of a sparse file that are stored in the archive. Everything between them is zero.
/// </summary>
internal sealed class TarSparseMap(long realSize)
{
    private readonly List<(long Offset, long Length)> _segments = [];
    private long _end;

    /// <summary>The size of the file with its holes.</summary>
    internal long RealSize { get; } = realSize;

    /// <summary>The number of bytes stored in the archive.</summary>
    internal long StoredSize { get; private set; }

    internal IReadOnlyList<(long Offset, long Length)> Segments => _segments;

    internal void Add(long offset, long length)
    {
        // The stream depends on ordered segments within the file. This also keeps
        // StoredSize from overflowing, as it can't exceed RealSize.
        if (offset < _end || length < 0 || offset > RealSize || length > RealSize - offset)
        {
            throw new InvalidFormatException(
                $"Invalid TAR sparse segment: offset {offset}, length {length}."
            );
        }

        _end = offset + length;
        StoredSize += length;
        // GNU tar marks the end of a file with a hole at its end by an empty segment.
        if (length > 0)
        {
            _segments.Add((offset, length));
        }
    }
}
