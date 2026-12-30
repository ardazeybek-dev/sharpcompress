using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Common.Tar.Headers;
using SharpCompress.IO;

namespace SharpCompress.Common.Tar;

/// <summary>
/// Reads a sparse file: the stored parts come from the archive and the holes are zero.
/// </summary>
internal sealed partial class TarSparseStream(Stream data, TarSparseMap map)
    : AsyncDisposableStream,
        IFaultableStream
{
    private int _segment;
    private long _position;

    /// <summary>
    /// Leaves out the holes. Skipping an entry only has to consume its stored data, and a small
    /// archive can hold a file with terabytes of zeros.
    /// </summary>
    internal bool SkipHoles { get; set; }

    public bool IsFaulted => data is IFaultableStream { IsFaulted: true };

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    // Limits a read to the current hole or segment.
    private int NextRead(int count, out bool isHole)
    {
        var hasSegment = _segment < map.Segments.Count;
        var (offset, length) = hasSegment ? map.Segments[_segment] : (map.RealSize, 0);
        if (SkipHoles && _position < offset)
        {
            _position = offset;
        }

        isHole = _position < offset;
        var end = isHole ? offset : offset + length;
        return (int)Math.Min(count, end - _position);
    }

    private void Advance(int count)
    {
        _position += count;
        if (_segment < map.Segments.Count)
        {
            var (offset, length) = map.Segments[_segment];
            if (_position == offset + length)
            {
                _segment++;
            }
        }
    }

    // Leaves the archive at the next header.
    [Zomp.SyncMethodGenerator.CreateSyncVersion]
    private async ValueTask SkipRemainingDataAsync(CancellationToken cancellationToken) =>
        await data.SkipAsync(cancellationToken).ConfigureAwait(false);

    public override int ReadByte()
    {
        var buffer = new byte[1];
        return Read(buffer, 0, 1) == 0 ? -1 : buffer[0];
    }

    [Zomp.SyncMethodGenerator.CreateSyncVersion]
    public override async Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    )
    {
        ThrowHelper.ValidateReadArguments(buffer, offset, count);
        cancellationToken.ThrowIfCancellationRequested();
        var read = NextRead(count, out var isHole);
        if (isHole)
        {
            Array.Clear(buffer, offset, read);
        }
        else
        {
            read = await data.ReadAsync(buffer, offset, read, cancellationToken)
                .ConfigureAwait(false);
        }
        if (_position == map.RealSize)
        {
            await SkipRemainingDataAsync(cancellationToken).ConfigureAwait(false);
        }
        Advance(read);
        return read;
    }

#if !LEGACY_DOTNET
    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var read = NextRead(buffer.Length, out var isHole);
        if (isHole)
        {
            buffer.Span.Slice(0, read).Clear();
        }
        else
        {
            read = await data.ReadAsync(buffer.Slice(0, read), cancellationToken)
                .ConfigureAwait(false);
        }
        if (_position == map.RealSize)
        {
            await SkipRemainingDataAsync(cancellationToken).ConfigureAwait(false);
        }
        Advance(read);
        return read;
    }
#endif

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            data.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await data.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}
