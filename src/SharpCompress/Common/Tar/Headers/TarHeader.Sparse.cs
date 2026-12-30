using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.IO;

namespace SharpCompress.Common.Tar.Headers;

internal sealed partial class TarHeader
{
    // The header blocks and PAX 1.0 data blocks of a sparse map are not bounded by a size
    // field that is known to be small, so limit them like the other metadata.
    private const int MAX_SPARSE_MAP_SIZE = 1024 * 1024;

    private const int GNU_SPARSE_ENTRY_SIZE = 24;

    /// <summary>
    /// The stored parts of a sparse file, or null for any other entry.
    /// <see cref="Size"/> is the number of stored bytes in both cases.
    /// </summary>
    internal TarSparseMap? SparseMap { get; private set; }

    /// <summary>The GNU.sparse.* records of a PAX header.</summary>
    internal sealed class PaxSparseMetadata
    {
        internal string? Name { get; set; }
        internal long? RealSize { get; set; }
        internal string? Major { get; set; }
        internal string? Minor { get; set; }

        // Offsets and lengths, alternating.
        internal List<long> Map { get; } = [];

        // Version 1.0 stores the map in front of the file data, the older versions in the header.
        internal bool IsMapInData => Major == "1" && Minor == "0";

        internal bool IsMapInHeader =>
            RealSize is not null
            && (Major is null || Major == "0" && Minor is "0" or "1")
            && Map.Count > 0;
    }

    private static bool ApplyPaxSparseKeyValue(PaxMetadata metadata, string key, string value)
    {
        if (!key.StartsWith("GNU.sparse.", StringComparison.Ordinal))
        {
            return false;
        }

        var sparse = metadata.Sparse ??= new PaxSparseMetadata();
        switch (key)
        {
            case "GNU.sparse.major":
                sparse.Major = value;
                break;
            case "GNU.sparse.minor":
                sparse.Minor = value;
                break;
            case "GNU.sparse.name":
                sparse.Name = value;
                break;
            case "GNU.sparse.size":
            case "GNU.sparse.realsize":
                sparse.RealSize = ParsePaxInt64(value, key, allowNegative: false);
                break;
            case "GNU.sparse.offset":
            case "GNU.sparse.numbytes":
                // Version 0.0 repeats this pair of records for each segment.
                if (sparse.Map.Count % 2 != (key == "GNU.sparse.offset" ? 0 : 1))
                {
                    throw new InvalidFormatException($"Unexpected PAX record '{key}'.");
                }
                sparse.Map.Add(ParsePaxInt64(value, key, allowNegative: false));
                break;
            case "GNU.sparse.map":
                sparse.Map.Clear();
                foreach (var number in value.Split(','))
                {
                    sparse.Map.Add(ParsePaxInt64(number, key, allowNegative: false));
                }
                break;
        }
        return true;
    }

    // The GNU format keeps the first four segments in the header and the others in blocks
    // between the header and the data.
    [Zomp.SyncMethodGenerator.CreateSyncVersion]
    private static async ValueTask<TarSparseMap> ReadGnuSparseMapAsync(
        Stream stream,
        byte[] header,
        CancellationToken cancellationToken
    )
    {
        var map = new TarSparseMap(ReadNumber(header, 483));
        AddGnuSparseSegments(map, header, 386, 4);

        var isExtended = header[482] != 0;
        var block = isExtended ? new byte[BLOCK_SIZE] : [];
        for (var size = BLOCK_SIZE; isExtended; size += BLOCK_SIZE)
        {
            ThrowIfSparseMapTooLarge(size);
            await stream
                .ReadExactAsync(block, 0, BLOCK_SIZE, cancellationToken)
                .ConfigureAwait(false);
            AddGnuSparseSegments(map, block, 0, 21);
            isExtended = block[504] != 0;
        }
        return map;
    }

    private static void AddGnuSparseSegments(
        TarSparseMap map,
        byte[] buffer,
        int offset,
        int maxCount
    )
    {
        for (var i = 0; i < maxCount && buffer[offset] != 0; i++, offset += GNU_SPARSE_ENTRY_SIZE)
        {
            map.Add(ReadNumber(buffer, offset), ReadNumber(buffer, offset + 12));
        }
    }

    [Zomp.SyncMethodGenerator.CreateSyncVersion]
    private async ValueTask ReadPaxSparseMapAsync(
        Stream stream,
        PaxSparseMetadata? sparse,
        CancellationToken cancellationToken
    )
    {
        if (sparse is null || EntryType is not (EntryType.File or EntryType.OldFile))
        {
            return;
        }

        if (sparse.IsMapInData)
        {
            await ReadPaxSparseMapFromDataAsync(stream, sparse.Map, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (!sparse.IsMapInHeader)
        {
            return;
        }

        if (sparse.RealSize is not { } realSize || sparse.Map.Count % 2 != 0)
        {
            throw new InvalidFormatException("Incomplete PAX sparse file records.");
        }

        var map = new TarSparseMap(realSize);
        for (var i = 0; i < sparse.Map.Count; i += 2)
        {
            map.Add(sparse.Map[i], sparse.Map[i + 1]);
        }
        SparseMap = map;

        // The path of the entry is only a placeholder such as "GNUSparseFile.0/name".
        if (!string.IsNullOrEmpty(sparse.Name))
        {
            Name = sparse.Name;
        }
    }

    // The number of segments, then the offset and length of each, one decimal number per line
    // and padded to a whole block. The blocks count towards the size of the entry.
    [Zomp.SyncMethodGenerator.CreateSyncVersion]
    private async ValueTask ReadPaxSparseMapFromDataAsync(
        Stream stream,
        List<long> map,
        CancellationToken cancellationToken
    )
    {
        map.Clear();
        long? remaining = null;
        var number = 0L;
        var hasDigits = false;
        var block = new byte[BLOCK_SIZE];

        for (var size = BLOCK_SIZE; remaining is not 0; size += BLOCK_SIZE)
        {
            ThrowIfSparseMapTooLarge(size);
            if (Size < BLOCK_SIZE)
            {
                throw new InvalidFormatException("The TAR sparse map exceeds the entry.");
            }
            await stream
                .ReadExactAsync(block, 0, BLOCK_SIZE, cancellationToken)
                .ConfigureAwait(false);
            Size -= BLOCK_SIZE;

            foreach (var b in block)
            {
                if (remaining is 0)
                {
                    break;
                }
                if (b == '\n' && hasDigits)
                {
                    if (remaining is null)
                    {
                        remaining = checked(number * 2);
                    }
                    else
                    {
                        map.Add(number);
                        remaining--;
                    }
                    number = 0;
                    hasDigits = false;
                }
                else if (b is >= (byte)'0' and <= (byte)'9')
                {
                    number = checked(number * 10 + (b - '0'));
                    hasDigits = true;
                }
                else
                {
                    throw new InvalidFormatException("Invalid number in a TAR sparse map.");
                }
            }
        }
    }

    private static void ThrowIfSparseMapTooLarge(int size)
    {
        if (size > MAX_SPARSE_MAP_SIZE)
        {
            throw new InvalidFormatException(
                $"The TAR sparse map exceeds the maximum allowed size of {MAX_SPARSE_MAP_SIZE} bytes."
            );
        }
    }

    // A map that needs more data than the entry has would read into the next header. Data after
    // the last segment is allowed and skipped.
    private void ValidateSparseMap()
    {
        if (SparseMap is not null && SparseMap.StoredSize > Size)
        {
            throw new InvalidFormatException(
                $"The TAR sparse map covers {SparseMap.StoredSize} bytes, but the entry only has {Size}."
            );
        }
    }
}
