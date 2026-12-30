using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Common.Tar.Headers;

namespace SharpCompress.Common.Tar;

internal sealed class TarFilePart : FilePart
{
    private readonly Stream? _seekableStream;

    internal TarFilePart(TarHeader header, Stream? seekableStream)
        : base(header.ArchiveEncoding)
    {
        _seekableStream = seekableStream;
        Header = header;
    }

    internal TarHeader Header { get; }

    internal override string? FilePartName => Header?.Name;

    internal override Stream GetCompressedStream()
    {
        if (_seekableStream != null)
        {
            _seekableStream.Position = Header.DataStartPosition ?? 0;
            return ExpandSparseFile(new TarReadOnlySubStream(_seekableStream, Header.Size));
        }
        return ExpandSparseFile(Header.PackedStream.NotNull());
    }

    private Stream ExpandSparseFile(Stream data) =>
        Header.SparseMap is { } map ? new TarSparseStream(data, map) : data;

    internal override ValueTask<Stream?> GetCompressedStreamAsync(
        CancellationToken cancellationToken = default
    ) => new(GetCompressedStream());

    internal override Stream? GetRawStream() => null;
}
