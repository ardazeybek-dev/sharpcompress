using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Archives;
using SharpCompress.Archives.Tar;
using SharpCompress.Common;
using SharpCompress.Readers;
using SharpCompress.Readers.Tar;
using SharpCompress.Test.Mocks;
using SharpCompress.Writers.Tar;
using Xunit;

namespace SharpCompress.Test.Tar;

/// <summary>
/// The archives have the layout that "tar --sparse" of GNU tar writes, see
/// https://www.gnu.org/software/tar/manual/html_node/Sparse-Formats.html
/// </summary>
public class TarSparseFileTests
{
    private const string Gnu = "gnu";
    private const string Pax00 = "0.0";
    private const string Pax01 = "0.1";
    private const string Pax10 = "1.0";

    // More than the four segments that fit in a GNU header and the 21 of an extension block.
    // The file starts and ends with a hole.
    private static readonly (long Offset, int Length)[] Segments = Enumerable
        .Range(0, 30)
        .Select(i => (1024L + i * 2048L, i == 29 ? 100 : 512))
        .ToArray();

    private const long RealSize = 100_000;

    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var format in new[] { Gnu, Pax00, Pax01, Pax10 })
        {
            data.Add(format, false);
            data.Add(format, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Reader_Restores_Holes(string format, bool useAsync)
    {
        using var stream = new MemoryStream(CreateArchive(format, Segments, RealSize));
        var entries = new List<(string? Key, long Size, byte[] Content)>();
        if (useAsync)
        {
            await using var reader = await TarReader.OpenAsyncReader(
                new AsyncOnlyStream(stream, false),
                ReaderOptions.ForExternalStream,
                CancellationToken.None
            );
            while (await reader.MoveToNextEntryAsync(CancellationToken.None))
            {
                using var content = new MemoryStream();
                await reader.WriteEntryToAsync(content, CancellationToken.None);
                entries.Add((reader.Entry.Key, reader.Entry.Size, content.ToArray()));
            }
        }
        else
        {
            using var reader = TarReader.OpenReader(stream, ReaderOptions.ForExternalStream);
            while (reader.MoveToNextEntry())
            {
                using var content = new MemoryStream();
                reader.WriteEntryTo(content);
                entries.Add((reader.Entry.Key, reader.Entry.Size, content.ToArray()));
            }
        }

        AssertEntries(entries);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Archive_Restores_Holes(string format, bool useAsync)
    {
        using var stream = new MemoryStream(CreateArchive(format, Segments, RealSize));
        var entries = new List<(string? Key, long Size, byte[] Content)>();
        if (useAsync)
        {
            await using var archive = await TarArchive.OpenAsyncArchive(
                new AsyncOnlyStream(stream, false),
                ReaderOptions.ForExternalStream
            );
            await foreach (var entry in archive.EntriesAsync)
            {
                using var content = new MemoryStream();
                using (var entryStream = await entry.OpenEntryStreamAsync())
                {
                    await entryStream.CopyToAsync(content);
                }
                entries.Add((entry.Key, entry.Size, content.ToArray()));
            }
        }
        else
        {
            using var archive = TarArchive.OpenArchive(stream, ReaderOptions.ForExternalStream);
            entries.AddRange(ReadArchive(archive));
        }

        AssertEntries(entries);
    }

    [Theory]
    [InlineData(Gnu)]
    [InlineData(Pax00)]
    [InlineData(Pax01)]
    [InlineData(Pax10)]
    public void Saved_Archive_Has_The_Whole_File(string format)
    {
        using var saved = new MemoryStream();
        using (var stream = new MemoryStream(CreateArchive(format, Segments, RealSize)))
        using (var archive = TarArchive.OpenArchive(stream, ReaderOptions.ForExternalStream))
        {
            archive.SaveTo(saved, new TarWriterOptions(CompressionType.None, true));
        }

        saved.Position = 0;
        using var reopened = TarArchive.OpenArchive(saved, ReaderOptions.ForExternalStream);
        AssertEntries(ReadArchive(reopened).ToList());
    }

    // Reading the zeros of this file would take minutes.
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Skipping_An_Entry_Does_Not_Read_Its_Holes(string format, bool useAsync)
    {
        const long size = 1L << 42;
        using var stream = new MemoryStream(CreateArchive(format, [(size - 700, 700)], size));
        if (useAsync)
        {
            await using var reader = await TarReader.OpenAsyncReader(
                new AsyncOnlyStream(stream, false),
                ReaderOptions.ForExternalStream,
                CancellationToken.None
            );
            Assert.True(await reader.MoveToNextEntryAsync(CancellationToken.None));
            Assert.Equal(size, reader.Entry.Size);
            await using (var entryStream = await reader.OpenEntryStreamAsync())
            {
                Assert.Equal(10, await entryStream.ReadAsync(new byte[10], 0, 10));
            }
            Assert.True(await reader.MoveToNextEntryAsync(CancellationToken.None));
            Assert.Equal("next.txt", reader.Entry.Key);
        }
        else
        {
            using var reader = TarReader.OpenReader(stream, ReaderOptions.ForExternalStream);
            Assert.True(reader.MoveToNextEntry());
            Assert.Equal(size, reader.Entry.Size);
            Assert.True(reader.MoveToNextEntry());
            Assert.Equal("next.txt", reader.Entry.Key);
        }
    }

    [Theory]
    [InlineData(Gnu)]
    [InlineData(Pax00)]
    [InlineData(Pax01)]
    [InlineData(Pax10)]
    public void File_Without_Data_Is_One_Hole(string format)
    {
        using var stream = new MemoryStream(CreateArchive(format, [(5000, 0)], 5000));
        using var archive = TarArchive.OpenArchive(stream, ReaderOptions.ForExternalStream);

        var entries = ReadArchive(archive).ToList();

        Assert.Equal(["sparse.img", "next.txt"], entries.Select(x => x.Key));
        Assert.Equal(new byte[5000], entries[0].Content);
    }

    [Theory]
    [InlineData(0, 600, 512, 100)] // overlap
    [InlineData(1024, 100, 0, 100)] // wrong order
    [InlineData(0, 512, 4000, 200)] // past the end of the file
    public void Invalid_Segments_Are_Rejected(long offset1, int length1, long offset2, int length2)
    {
        foreach (var format in new[] { Gnu, Pax00, Pax01, Pax10 })
        {
            var archive = CreateArchive(format, [(offset1, length1), (offset2, length2)], 4096);
            Assert.False(TarArchive.IsTarFile(new MemoryStream(archive)));
        }
    }

    private static IEnumerable<(string? Key, long Size, byte[] Content)> ReadArchive(
        IWritableArchive<TarWriterOptions> archive
    )
    {
        foreach (var entry in archive.Entries)
        {
            using var content = new MemoryStream();
            using (var entryStream = entry.OpenEntryStream())
            {
                entryStream.CopyTo(content);
            }
            yield return (entry.Key, entry.Size, content.ToArray());
        }
    }

    private static void AssertEntries(List<(string? Key, long Size, byte[] Content)> entries)
    {
        Assert.Equal(["sparse.img", "next.txt"], entries.Select(x => x.Key));
        Assert.Equal(RealSize, entries[0].Size);

        var expected = new byte[RealSize];
        var data = CreateData(Segments);
        var position = 0;
        foreach (var (offset, length) in Segments)
        {
            Array.Copy(data, position, expected, offset, length);
            position += length;
        }
        Assert.Equal(expected, entries[0].Content);
        Assert.Equal("next", Encoding.ASCII.GetString(entries[1].Content));
    }

    private static byte[] CreateData((long Offset, int Length)[] segments) =>
        Enumerable.Range(0, segments.Sum(x => x.Length)).Select(i => (byte)(i % 255 + 1)).ToArray();

    private static byte[] CreateArchive(
        string format,
        (long Offset, int Length)[] segments,
        long realSize
    )
    {
        var output = new MemoryStream();
        var data = CreateData(segments);
        if (format == Gnu)
        {
            WriteGnuHeader(output, segments, realSize, data.Length);
        }
        else
        {
            var numbers = segments.SelectMany(x => new[] { x.Offset, x.Length }).ToArray();
            var records = new StringBuilder();
            void Record(string key, object value) => records.Append(PaxRecord(key, $"{value}"));

            var name = format == Pax00 ? "sparse.img" : "GNUSparseFile.0/sparse.img";
            if (format == Pax10)
            {
                Record("GNU.sparse.major", 1);
                Record("GNU.sparse.minor", 0);
                Record("GNU.sparse.name", "sparse.img");
                Record("GNU.sparse.realsize", realSize);
                var map = string.Concat(numbers.Prepend(segments.Length).Select(x => $"{x}\n"));
                data = Pad(Encoding.ASCII.GetBytes(map)).Concat(data).ToArray();
            }
            else
            {
                Record("GNU.sparse.size", realSize);
                Record("GNU.sparse.numblocks", segments.Length);
                if (format == Pax01)
                {
                    Record("GNU.sparse.name", "sparse.img");
                    Record("GNU.sparse.map", string.Join(",", numbers));
                }
                else
                {
                    foreach (var (offset, length) in segments)
                    {
                        Record("GNU.sparse.offset", offset);
                        Record("GNU.sparse.numbytes", length);
                    }
                }
            }

            var pax = Encoding.ASCII.GetBytes(records.ToString());
            WriteHeader(output, "PaxHeaders/sparse.img", 'x', pax.Length);
            Write(output, Pad(pax));
            WriteHeader(output, name, '0', data.Length);
        }
        Write(output, Pad(data));

        WriteHeader(output, "next.txt", '0', 4);
        Write(output, Pad(Encoding.ASCII.GetBytes("next")));
        Write(output, new byte[1024]);
        return output.ToArray();
    }

    private static void WriteGnuHeader(
        Stream output,
        (long Offset, int Length)[] segments,
        long realSize,
        int storedSize
    )
    {
        static void PutSegments(byte[] block, int offset, IEnumerable<(long, int)> segments)
        {
            foreach (var (segmentOffset, length) in segments)
            {
                PutNumber(block, offset, segmentOffset);
                PutNumber(block, offset + 12, length);
                offset += 24;
            }
        }

        WriteHeader(output, "sparse.img", 'S', storedSize, "ustar  \0", header =>
        {
            PutSegments(header, 386, segments.Take(4));
            header[482] = (byte)(segments.Length > 4 ? 1 : 0);
            PutNumber(header, 483, realSize);
        });
        for (var i = 4; i < segments.Length; i += 21)
        {
            var block = new byte[512];
            PutSegments(block, 0, segments.Skip(i).Take(21));
            block[504] = (byte)(segments.Length > i + 21 ? 1 : 0);
            Write(output, block);
        }
    }

    // Eleven octal digits, or base-256 for larger numbers.
    private static void PutNumber(byte[] block, int offset, long value)
    {
        if (value < 1L << 33)
        {
            var digits = Convert.ToString(value, 8).PadLeft(11, '0');
            Encoding.ASCII.GetBytes(digits).CopyTo(block, offset);
            return;
        }

        block[offset] = 0x80;
        for (var i = 11; value != 0; i--, value >>= 8)
        {
            block[offset + i] = (byte)value;
        }
    }

    private static string PaxRecord(string key, string value)
    {
        var length = key.Length + value.Length + 3;
        var total = length + $"{length}".Length;
        total = length + $"{total}".Length;
        return $"{total} {key}={value}\n";
    }

    private static void WriteHeader(
        Stream output,
        string name,
        char type,
        int size,
        string magic = "ustar\000",
        Action<byte[]>? change = null
    )
    {
        var header = new byte[512];
        void Put(string value, int offset) => Encoding.ASCII.GetBytes(value).CopyTo(header, offset);

        Put(name, 0);
        Put("0000644", 100);
        PutNumber(header, 124, size);
        PutNumber(header, 136, 0);
        Put("        ", 148);
        header[156] = (byte)type;
        Put(magic, 257);
        change?.Invoke(header);
        Put(Convert.ToString(header.Sum(b => b), 8).PadLeft(6, '0') + "\0 ", 148);
        Write(output, header);
    }

    private static void Write(Stream output, byte[] data) => output.Write(data, 0, data.Length);

    private static byte[] Pad(byte[] data)
    {
        var padded = new byte[(data.Length + 511) / 512 * 512];
        data.CopyTo(padded, 0);
        return padded;
    }
}
