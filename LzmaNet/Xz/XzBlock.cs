// SPDX-License-Identifier: 0BSD

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

using LzmaNet.Check;
using LzmaNet.Compatibility;
using LzmaNet.Filters;
using LzmaNet.Lzma2;

namespace LzmaNet.Xz;

/// <summary>
/// Reads and writes XZ blocks (block header + LZMA2 data + padding + check).
/// </summary>
internal static class XzBlock
{
    // A valid block that cannot be buffered whole is not a data error.
    private const string BlockTooLarge = "XZ block is too large for this decoder.";

    internal readonly record struct BlockBufferResult(
        bool HasBlock, byte[]? Buffer, int Length, long UnpaddedSize, long UncompressedSize);

    /// <summary>
    /// Reads and decodes a single XZ block from the stream.
    /// Returns false if an index indicator (0x00) is found instead of a block.
    /// </summary>
    public static bool ReadBlock(Stream stream, int checkType, Stream output,
                                  out long unpaddedSize, out long uncompressedSize)
    {
        bool hasBlock = ReadBlockToBuffer(stream, checkType, ArrayPool<byte>.Shared, out byte[]? buffer,
            out int length, out unpaddedSize, out uncompressedSize);
        if (!hasBlock)
            return false;

        try
        {
            output.Write(buffer!.AsSpan(0, length));
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer!);
        }
    }

    /// <summary>
    /// Reads and decodes a block, transferring ownership of a pooled output buffer to the caller.
    /// <paramref name="maxOutputSize"/> caps the block's claimed uncompressed size;
    /// exceeding it throws <see cref="LzmaMemoryLimitException"/> BEFORE any large
    /// allocation happens (decompression-bomb protection).
    /// <paramref name="expectedUncompressedSize"/> is a size known from elsewhere (an index
    /// record), or -1. It bounds a block whose header has no size as that size would; a
    /// header size that differs from it is a data error. <paramref name="expectedUnpaddedSize"/>
    /// does the same for the compressed data (plus header and check).
    /// </summary>
    internal static bool ReadBlockToBuffer(Stream stream, int checkType,
        ArrayPool<byte> pool,
        out byte[]? outputBuffer, out int outputLength,
        out long unpaddedSize, out long uncompressedSize,
        long maxOutputSize = long.MaxValue, long expectedUncompressedSize = -1, long expectedUnpaddedSize = -1)
    {
        outputBuffer = null;
        outputLength = 0;
        unpaddedSize = 0;
        uncompressedSize = 0;

        byte[]? header = ReadBlockHeaderBytes(stream);
        if (header == null)
            return false; // Index indicator
        ReadBlockBodyToBuffer(stream, header, checkType, pool, out outputBuffer, out outputLength,
            out unpaddedSize, out uncompressedSize, maxOutputSize,
            expectedUncompressedSize, expectedUnpaddedSize);
        return true;
    }

    /// <summary>
    /// Reads a block header (size byte through CRC32), or returns null at the index indicator.
    /// The CRC32 is verified by the caller's parser.
    /// </summary>
    internal static byte[]? ReadBlockHeaderBytes(Stream stream)
    {
        int headerSizeByte = stream.ReadByte();
        if (headerSizeByte < 0)
            throw new LzmaDataErrorException("Unexpected end of XZ stream.");
        if (headerSizeByte == 0)
            return null;
        byte[] header = new byte[(headerSizeByte + 1) * 4];
        header[0] = (byte)headerSizeByte;
        ReadExact(stream, header.AsSpan(1));
        return header;
    }

    /// <summary>
    /// The header fields that decide how a block is decoded. Sizes are -1 when absent.
    /// <c>Filters</c> are the BCJ/Delta filters (ID, properties) in header order, LZMA2 excluded.
    /// </summary>
    internal readonly record struct BlockHeaderInfo(
        long CompressedSize, long UncompressedSize, int DictSize, (ulong Id, byte[] Props)[] Filters);

    /// <summary>
    /// Validates a block header (CRC32, flags, filter chain, padding) and returns its fields.
    /// Unlike <see cref="ReadBlockBodyToBuffer"/>, sizes above 2 GiB are accepted here.
    /// </summary>
    internal static BlockHeaderInfo ParseBlockHeader(byte[] header)
    {
        int headerDataLen = header.Length - 4;
        var data = header.AsSpan(0, headerDataLen);
        if (!Crc32.Verify(data, header.AsSpan(headerDataLen, 4)))
            throw new LzmaDataErrorException("XZ block header CRC32 mismatch.");
        byte flags = header[1];
        if ((flags & 0x3C) != 0)
            throw new LzmaDataErrorException("Reserved bits set in XZ block flags.");
        int pos = 2;
        long comp = (flags & 0x40) != 0 ? ToVli(ReadMultibyteInt(data, ref pos)) : -1;
        long uncomp = (flags & 0x80) != 0 ? ToVli(ReadMultibyteInt(data, ref pos)) : -1;
        if (comp == 0)
            throw new LzmaDataErrorException("XZ block compressed size is zero.");
        int numFilters = (flags & 0x03) + 1;
        var filters = new (ulong Id, byte[] Props)[numFilters - 1];
        ulong id = 0;
        byte[] props = [];
        for (int f = 0; f < numFilters; f++)
        {
            id = ReadMultibyteInt(data, ref pos);
            ulong size = ReadMultibyteInt(data, ref pos);
            if (size > (ulong)(headerDataLen - pos))
                throw new LzmaDataErrorException("XZ filter properties exceed the block header.");
            props = data.Slice(pos, (int)size).ToArray();
            pos += (int)size;
            if (!FilterFactory.IsSupported(id))
                throw new LzmaException($"Unsupported XZ filter: 0x{id:X}.");
            if (f < filters.Length)
            {
                // LZMA2 is only valid as the last filter (liblzma's lzma_validate_chain).
                if (id == XzConstants.FilterIdLzma2)
                    throw new LzmaDataErrorException("LZMA2 must be the last filter in an XZ block.");
                // Validates the start offset now, before any of the block's data is read:
                // a multi-threaded or streamed read may buffer the whole body first.
                FilterFactory.GetStartPosition(id, props);
                filters[f] = (id, props);
            }
        }
        if (id != XzConstants.FilterIdLzma2)
            throw new LzmaException("Last filter in XZ block must be LZMA2.");
        if (props.Length != 1)
            throw new LzmaDataErrorException("Invalid LZMA2 filter properties size.");
        foreach (byte b in data[pos..])
            if (b != 0) throw new LzmaDataErrorException("Non-zero padding in XZ block header.");
        return new BlockHeaderInfo(comp, uncomp, Lzma2Encoder.DecodeDictSize(props[0]), filters);
    }

    private static long ToVli(ulong value) => value <= long.MaxValue / 4
        ? (long)value
        : throw new LzmaDataErrorException("XZ block size field is out of range.");

    /// <summary>
    /// Decodes the rest of a block whose header was already read into <paramref name="headerBuf"/>.
    /// See <see cref="ReadBlockToBuffer"/> for <paramref name="expectedUncompressedSize"/> and
    /// <paramref name="expectedUnpaddedSize"/>.
    /// </summary>
    internal static void ReadBlockBodyToBuffer(Stream stream, byte[] headerBuf, int checkType,
        ArrayPool<byte> pool,
        out byte[]? outputBuffer, out int outputLength,
        out long unpaddedSize, out long uncompressedSize,
        long maxOutputSize, long expectedUncompressedSize = -1, long expectedUnpaddedSize = -1)
    {
        outputBuffer = null;
        outputLength = 0;
        unpaddedSize = 0;
        uncompressedSize = 0;
        int headerSize = headerBuf.Length;
        {
            // Verify CRC32 of header
            int headerDataLen = headerSize - 4;
            if (!Crc32.Verify(headerBuf.AsSpan(0, headerDataLen),
                              headerBuf.AsSpan(headerDataLen, 4)))
            {
                throw new LzmaDataErrorException("XZ block header CRC32 mismatch.");
            }

            // Parse block header
            int pos = 1;
            byte blockFlags = headerBuf[pos++];
            int numFilters = (blockFlags & 0x03) + 1;
            bool hasCompressedSize = (blockFlags & 0x40) != 0;
            bool hasUncompressedSize = (blockFlags & 0x80) != 0;

            // Check reserved bits (bits 2-5 must be 0)
            if ((blockFlags & 0x3C) != 0)
                throw new LzmaDataErrorException("Reserved bits set in XZ block flags.");

            ulong compressedValue = hasCompressedSize
                ? ReadMultibyteInt(headerBuf.AsSpan(0, headerDataLen), ref pos) : 0;
            ulong uncompressedValue = hasUncompressedSize
                ? ReadMultibyteInt(headerBuf.AsSpan(0, headerDataLen), ref pos) : 0;
            if (expectedUncompressedSize >= 0)
            {
                // A header that disagrees is corrupt, whatever its size; otherwise the
                // caller's size bounds an unsized block as a header size would.
                if (hasUncompressedSize && uncompressedValue != (ulong)expectedUncompressedSize)
                    throw new LzmaDataErrorException(
                        $"XZ block size ({uncompressedValue}) does not match the index record ({expectedUncompressedSize}).");
                hasUncompressedSize = true;
                uncompressedValue = (ulong)expectedUncompressedSize;
            }
            // LZMA2 bytes the caller's size leaves room for.
            long maxCompressedSize = expectedUnpaddedSize < 0 ? long.MaxValue
                : expectedUnpaddedSize - headerSize - XzConstants.GetCheckSize(checkType);
            if (hasCompressedSize && expectedUnpaddedSize >= 0 && compressedValue != (ulong)Math.Max(maxCompressedSize, 0))
                throw new LzmaDataErrorException(
                    $"XZ block's compressed size ({compressedValue}) does not match the index record's unpadded size ({expectedUnpaddedSize}).");
            // The configured limit before this decoder's own, as on the streamed paths.
            if (uncompressedValue > (ulong)maxOutputSize)
                throw new LzmaMemoryLimitException(
                    $"XZ block claims {uncompressedValue:N0} uncompressed bytes, exceeding the configured limit.");
            long compressedSizeField = ToSupportedSize(compressedValue, "XZ block compressed size");
            long uncompSizeField = ToSupportedSize(uncompressedValue, "XZ block uncompressed size");

            // Read all filters
            var filterInfos = new (ulong id, byte[] props)[numFilters];
            int lzma2DictSize = 0;
            for (int f = 0; f < numFilters; f++)
            {
                ulong filterId = ReadMultibyteInt(headerBuf.AsSpan(0, headerDataLen), ref pos);
                ulong filterPropsSizeValue = ReadMultibyteInt(
                    headerBuf.AsSpan(0, headerDataLen), ref pos);
                if (filterPropsSizeValue > (ulong)(headerDataLen - pos))
                    throw new LzmaDataErrorException("XZ filter properties exceed the block header.");
                int filterPropsSize = (int)filterPropsSizeValue;

                byte[] filterProps = new byte[filterPropsSize];
                headerBuf.AsSpan(pos, filterPropsSize).CopyTo(filterProps);
                pos += filterPropsSize;

                if (!FilterFactory.IsSupported(filterId))
                    throw new LzmaException($"Unsupported XZ filter: 0x{filterId:X}.");

                if (f < numFilters - 1 && filterId == XzConstants.FilterIdLzma2)
                    throw new LzmaDataErrorException("LZMA2 must be the last filter in an XZ block.");

                filterInfos[f] = (filterId, filterProps);
            }

            // Last filter must be LZMA2
            if (filterInfos[numFilters - 1].id != XzConstants.FilterIdLzma2)
                throw new LzmaException("Last filter in XZ block must be LZMA2.");

            // Decode LZMA2 dict size from last filter's properties
            var lzma2Props = filterInfos[numFilters - 1].props;
            if (lzma2Props.Length != 1)
                throw new LzmaDataErrorException("Invalid LZMA2 filter properties size.");
            lzma2DictSize = Lzma2Encoder.DecodeDictSize(lzma2Props[0]);

            // Create BCJ/Delta filters for non-LZMA2 filters
            (IBcjFilter Filter, uint StartPosition)[]? bcjFilters = null;
            if (numFilters > 1)
            {
                bcjFilters = new (IBcjFilter, uint)[numFilters - 1];
                for (int f = 0; f < numFilters - 1; f++)
                {
                    bcjFilters[f] = (
                        FilterFactory.Create(filterInfos[f].id, filterInfos[f].props),
                        FilterFactory.GetStartPosition(filterInfos[f].id, filterInfos[f].props));
                }
            }

            // Remaining bytes in header should be zero padding
            for (int i = pos; i < headerDataLen; i++)
            {
                if (headerBuf[i] != 0)
                    throw new LzmaDataErrorException("Non-zero padding in XZ block header.");
            }

            // Read compressed data
            long compDataSize;
            ReadOnlyMemory<byte> compressedData;
            byte[]? compressedRented = null;

            if (hasCompressedSize)
            {
                compDataSize = compressedSizeField;
                int compressedLength = (int)compDataSize;
                if (stream is MemoryStream memoryStream
                    && memoryStream.TryGetBuffer(out ArraySegment<byte> segment)
                    && memoryStream.Position <= memoryStream.Length - compressedLength)
                {
                    compressedData = segment.Array!.AsMemory(
                        segment.Offset + (int)memoryStream.Position, compressedLength);
                    memoryStream.Position += compressedLength;
                }
                else
                {
                    compressedRented = ReadToPooledBuffer(stream, compressedLength, pool);
                    compressedData = compressedRented.AsMemory(0, compressedLength);
                }
            }
            else
            {
                // LZMA2 chunk headers let us stop exactly at the end marker.
                compDataSize = ReadCompressedDataWithoutSize(stream, lzma2DictSize,
                    hasUncompressedSize ? uncompSizeField : -1,
                    bcjFilters, checkType, pool, out outputBuffer, out outputLength,
                    out uncompressedSize, out unpaddedSize, headerSize, maxOutputSize, maxCompressedSize);
                return; // Already handled output, padding, and check
            }

            try
            {
                // Decode LZMA2
                // Stop past the declared size (a data error) or, without one, past the
                // configured limit: both come before this decoder's own bound.
                long decodedSize = GetLzma2UncompressedSize(compressedData.Span,
                    hasUncompressedSize ? uncompSizeField : maxOutputSize);
                if (hasUncompressedSize && decodedSize != uncompSizeField)
                    throw new LzmaDataErrorException("XZ block uncompressed size mismatch.");
                if (decodedSize > maxOutputSize)
                    throw new LzmaMemoryLimitException(
                        $"XZ block claims {decodedSize:N0} uncompressed bytes, exceeding the configured limit.");

                byte[] decompBuf = DecodeLzma2(
                    compressedData, lzma2DictSize, decodedSize, pool,
                    out int decompressed);

                try
                {
                    // Apply BCJ filters in reverse order (decode direction)
                    if (bcjFilters != null)
                    {
                        for (int f = bcjFilters.Length - 1; f >= 0; f--)
                            bcjFilters[f].Filter.Decode(
                                decompBuf.AsSpan(0, decompressed), bcjFilters[f].StartPosition);
                    }

                    // Padding to 4-byte alignment
                    int paddingSize = (4 - (int)(compDataSize % 4)) % 4;
                    if (paddingSize > 0)
                    {
                        Span<byte> padBuf = stackalloc byte[paddingSize];
                        ReadExact(stream, padBuf);
                        for (int i = 0; i < paddingSize; i++)
                        {
                            if (padBuf[i] != 0)
                                throw new LzmaDataErrorException("Non-zero padding after XZ block data.");
                        }
                    }

                    // Read and verify check
                    int checkSize = XzConstants.GetCheckSize(checkType);
                    if (checkSize > 0)
                    {
                        Span<byte> checkBuf = stackalloc byte[64];
                        checkBuf = checkBuf[..checkSize];
                        ReadExact(stream, checkBuf);
                        VerifyCheck(checkType, decompBuf.AsSpan(0, decompressed), checkBuf);
                    }

                    unpaddedSize = headerSize + compDataSize + checkSize;
                    outputBuffer = decompBuf;
                    outputLength = decompressed;
                    uncompressedSize = decompressed;
                }
                finally
                {
                    if (!ReferenceEquals(decompBuf, outputBuffer) && decompBuf.Length > 0)
                        pool.Return(decompBuf);
                }
            }
            finally
            {
                if (compressedRented != null)
                    pool.Return(compressedRented);
            }
        }
    }

    /// <summary>
    /// Copies a block whose header was already read into a stream positioned at 0
    /// (header included), for <see cref="ReadBlockToBuffer"/>. Sized blocks are copied
    /// whole. Unsized blocks are copied chunk by chunk until the end marker, or until
    /// more than <paramref name="stopAbove"/> bytes (compressed or uncompressed) were seen; then
    /// <c>Complete</c> is false and the stream holds the chunks read so far.
    /// </summary>
    internal static async ValueTask<(MemoryStream Raw, bool Complete, long UncompressedSoFar)> ReadRawBlockBodyAsync(
        Stream stream, byte[] header, BlockHeaderInfo info, int checkType, long stopAbove,
        bool async, CancellationToken cancellationToken)
    {
        int checkSize = XzConstants.GetCheckSize(checkType);
        // Presize from the header, but never trust it for more than a few MiB up front.
        long declared = info.CompressedSize >= 0 ? header.Length + info.CompressedSize + 3 + checkSize : 0;
        var raw = new MemoryStream((int)Math.Min(declared, 4 << 20));
        try
        {
            raw.Write(header, 0, header.Length);
            long compressed;
            long uncompressed;
            if (info.CompressedSize >= 0)
            {
                if (declared > int.MaxValue - 64)
                    throw new LzmaException(BlockTooLarge);
                compressed = info.CompressedSize;
                if (async)
                    await CopyExactAsync(stream, raw, (int)compressed, cancellationToken).ConfigureAwait(false);
                else
                    CopyExact(stream, raw, (int)compressed);
                uncompressed = info.UncompressedSize >= 0
                    ? info.UncompressedSize
                    : GetLzma2UncompressedSize(raw.GetBuffer().AsSpan(header.Length, (int)compressed), stopAbove);
            }
            else
            {
                uncompressed = async
                    ? (await CopyLzma2StreamAsync(stream, raw, cancellationToken, stopAbove).ConfigureAwait(false)).UncompressedSize
                    : CopyLzma2Stream(stream, raw, stopAbove);
                compressed = raw.Length - header.Length;
                if (uncompressed < 0) // stopped early: too large to buffer
                    return (Rewind(raw, header.Length), false, uncompressed);
            }

            int tail = (int)((4 - (compressed & 3)) & 3) + checkSize;
            if (async)
                await CopyExactAsync(stream, raw, tail, cancellationToken).ConfigureAwait(false);
            else
                CopyExact(stream, raw, tail);
            bool complete = uncompressed <= stopAbove; // a sized block that decodes too large is streamed
            return (Rewind(raw, complete ? 0 : header.Length), complete, uncompressed);
        }
        catch
        {
            raw.Dispose();
            throw;
        }
    }

    private static MemoryStream Rewind(MemoryStream raw, int position)
    {
        raw.Position = position;
        return raw;
    }

    internal static async ValueTask<byte[]?> ReadBlockHeaderBytesAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] first = new byte[1];
        await ReadExactAsync(stream, first, cancellationToken).ConfigureAwait(false);
        if (first[0] == 0)
            return null;
        byte[] header = new byte[(first[0] + 1) * 4];
        header[0] = first[0];
        await ReadExactAsync(stream, header.AsMemory(1), cancellationToken).ConfigureAwait(false);
        return header;
    }

    /// <summary>
    /// Decodes LZMA2 data into an exactly sized pooled buffer.
    /// The caller returns the buffer to <paramref name="pool"/>.
    /// </summary>
    private static byte[] DecodeLzma2(ReadOnlyMemory<byte> compressedData, int dictSize,
        long uncompressedSize, ArrayPool<byte> pool, out int written)
    {
        if (uncompressedSize < 0 || uncompressedSize > Portable.ArrayMaxLength)
            throw new LzmaException(BlockTooLarge);

        int size = (int)uncompressedSize;
        byte[] buf = pool.Rent(Math.Max(size, 1));
        try
        {
            using var decoder = new Lzma2Decoder(dictSize);
            written = decoder.Decode(compressedData, buf.AsSpan(0, size));
            if (written != size)
                throw new LzmaDataErrorException("XZ block uncompressed size mismatch.");
            return buf;
        }
        catch
        {
            pool.Return(buf);
            throw;
        }
    }

    /// <summary>
    /// Handles the case where compressed size is not in the block header.
    /// Parses LZMA2 chunk headers so no bytes beyond the block are consumed.
    /// </summary>
    private static long ReadCompressedDataWithoutSize(Stream stream, int dictSize,
        long expectedUncompSize, (IBcjFilter Filter, uint StartPosition)[]? bcjFilters,
        int checkType, ArrayPool<byte> pool, out byte[] outputBuffer, out int outputLength,
        out long uncompressedSize, out long unpaddedSize, int headerSize,
        long maxOutputSize, long maxCompressedSize)
    {
        outputBuffer = null!;
        outputLength = 0;
        long decodedSize;
        ReadOnlyMemory<byte> compressedData;
        MemoryStream? compMs = null;
        // Stop past the expected size (a data error) or, without one, past the configured
        // limit: both come before this decoder's own bound in AddUncompressedSize.
        long stopAbove = expectedUncompSize >= 0 ? expectedUncompSize : maxOutputSize;
        if (stream is MemoryStream source && source.TryGetBuffer(out ArraySegment<byte> segment))
        {
            // A raw block already buffered in memory: find the end marker in place
            // instead of copying the LZMA2 data a second time.
            int start = segment.Offset + (int)source.Position;
            int available = (int)(source.Length - source.Position);
            decodedSize = ScanLzma2(segment.Array!.AsSpan(start, available), stopAbove, out int end);
            if (end < 0)
                decodedSize = -1;
            compressedData = segment.Array.AsMemory(start, Math.Max(end, 0));
            source.Position += Math.Max(end, 0);
        }
        else
        {
            compMs = new MemoryStream();
            decodedSize = CopyLzma2Stream(stream, compMs, stopAbove, maxCompressedSize);
            if (decodedSize < 0 && compMs.Length > maxCompressedSize)
                throw new LzmaDataErrorException("XZ block is longer than its index record.");
            compressedData = compMs.GetBuffer().AsMemory(0, checked((int)compMs.Length));
        }
        using var ownedCopy = compMs;
        if (expectedUncompSize >= 0 && decodedSize != expectedUncompSize)
            throw new LzmaDataErrorException("XZ block uncompressed size mismatch.");
        if (decodedSize < 0) // stopped above maxOutputSize
            throw new LzmaMemoryLimitException(
                $"XZ block decodes to more than {maxOutputSize:N0} bytes, exceeding the configured limit.");

        int compressedSize = compressedData.Length;
        byte[] decompBuf = DecodeLzma2(compressedData, dictSize, decodedSize, pool, out int decompressed);
        try
        {
            if (bcjFilters != null)
            {
                for (int f = bcjFilters.Length - 1; f >= 0; f--)
                    bcjFilters[f].Filter.Decode(
                        decompBuf.AsSpan(0, decompressed), bcjFilters[f].StartPosition);
            }

            int paddingSize = (4 - (compressedSize & 3)) & 3;
            for (int i = 0; i < paddingSize; i++)
            {
                int value = stream.ReadByte();
                if (value < 0)
                    throw new LzmaDataErrorException("Unexpected end of XZ stream.");
                if (value != 0)
                    throw new LzmaDataErrorException("Non-zero padding after XZ block data.");
            }

            int checkSize = XzConstants.GetCheckSize(checkType);
            if (checkSize > 0)
            {
                Span<byte> check = stackalloc byte[64];
                ReadExact(stream, check[..checkSize]);
                VerifyCheck(checkType, decompBuf.AsSpan(0, decompressed), check[..checkSize]);
            }

            outputBuffer = decompBuf;
            outputLength = decompressed;
            uncompressedSize = decompressed;
            unpaddedSize = headerSize + compressedSize + checkSize;
            return compressedSize;
        }
        finally
        {
            if (!ReferenceEquals(decompBuf, outputBuffer))
                pool.Return(decompBuf);
        }
    }

    /// <summary>
    /// Room reserved in front of the LZMA2 data for the block header, which is
    /// written once the compressed size is known: the most any header can take
    /// (its size byte counts 4-byte units).
    /// </summary>
    private const int MaxBlockHeaderSize = 1024;

    /// <summary>
    /// The most buffer <see cref="EncodeBlock"/> can need for a block of
    /// <paramref name="uncompressedLength"/> bytes: header room, LZMA2 data,
    /// padding and check. <see cref="Lzma2Encoder"/>'s chunks all cover at least 4 KiB,
    /// except a block's last, and it never writes a chunk larger than its input plus 6 header
    /// bytes (one that would expand is stored uncompressed, with 3), then a 1-byte
    /// end marker. <see cref="BlockOutput"/> enforces this bound.
    /// </summary>
    internal static long MaxEncodedBlockSize(int uncompressedLength, int checkType)
    {
        long chunks = (uncompressedLength + 4095L) / 4096;
        return MaxBlockHeaderSize + (long)uncompressedLength + 6 * chunks + 1
            + 3 + XzConstants.GetCheckSize(checkType);
    }

    /// <summary>
    /// The output buffer of a block, written as a stream. It grows by doubling as the
    /// encoder needs it, never past the block's <see cref="MaxEncodedBlockSize"/> or the
    /// longest array, and keeps what it grew to for the next block (see
    /// <see cref="TrimAfterBlock"/>), so a block that compresses well never holds its worst case. (A MemoryStream subclass would copy
    /// every span write twice: MemoryStream routes derived types through Stream's
    /// array fallback.)
    /// </summary>
    internal sealed class BlockOutput(int capacity) : Stream
    {
        private long _bound = long.MaxValue;
        private int _length;

        /// <summary>The block's bytes so far, from offset 0 (header room included).</summary>
        internal byte[] Buffer { get; private set; } = new byte[capacity];

        /// <summary>The largest buffer this may grow to; tests lower it.</summary>
        internal int MaxCapacity { get; init; } = Portable.ArrayMaxLength;

        /// <summary>Starts a block of at most <paramref name="bound"/> bytes, after the header room.</summary>
        internal void Begin(long bound)
        {
            _bound = bound;
            _length = 0;
            Reserve(MaxBlockHeaderSize);
            _length = MaxBlockHeaderSize;
        }

        /// <summary>
        /// Called once a block is written: lets go of a buffer the block used less than a
        /// quarter of, so one block that compressed badly does not pin its size for the life
        /// of the stream. Blocks of similar size keep reusing the same buffer.
        /// </summary>
        internal void TrimAfterBlock()
        {
            if (Buffer.Length > TrimFloor && _length < Buffer.Length / 4)
                Buffer = new byte[Math.Max(TrimFloor, _length)];
        }

        private const int TrimFloor = 64 * 1024;

        private void Reserve(int count)
        {
            long needed = (long)_length + count;
            if (needed > _bound) // before the room check: a reused buffer may be larger than this block's bound
                throw new InvalidOperationException("An XZ block exceeded its computed size bound.");
            if (needed <= Buffer.Length)
                return;
            if (needed > MaxCapacity)
                throw new LzmaException($"This XZ block is too large for this implementation: its compressed data would exceed the longest array ({MaxCapacity:N0} bytes). Use a smaller BlockSize.");
            byte[] bigger = new byte[Math.Min(Math.Max(needed, 2L * Buffer.Length), Math.Min(_bound, MaxCapacity))];
            Buffer.AsSpan(0, _length).CopyTo(bigger);
            Buffer = bigger;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

#if !NETSTANDARD2_0
        public override void Write(ReadOnlySpan<byte> buffer)
#else
        public void Write(ReadOnlySpan<byte> buffer)
#endif
        {
            Reserve(buffer.Length);
            buffer.CopyTo(Buffer.AsSpan(_length));
            _length += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            Reserve(1);
            Buffer[_length++] = value;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;

        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>
    /// Encodes a single XZ block (header + optional BCJ/Delta filter + LZMA2 data
    /// + padding + check) into <paramref name="output"/>. The integrity check is
    /// computed over the original (pre-filter) data, per the XZ specification.
    /// </summary>
    /// <returns>Where the block starts in <paramref name="output"/>'s buffer, its
    /// length, and its unpadded size for the index.</returns>
    internal static (int Start, int Length, long UnpaddedSize) EncodeBlock(
        ReadOnlyMemory<byte> uncompressedData, Lzma2Encoder encoder, int checkType,
        ulong filterId, byte[]? filterProps, BlockOutput output)
    {
        // Apply the optional pre-compression filter to a copy of the data.
        byte[]? filteredRented = null;
        ReadOnlyMemory<byte> lzma2Input = uncompressedData;
        if (filterId != 0)
        {
            filteredRented = ArrayPool<byte>.Shared.Rent(Math.Max(uncompressedData.Length, 1));
            uncompressedData.Span.CopyTo(filteredRented);
            FilterFactory.Create(filterId, filterProps)
                .Encode(filteredRented.AsSpan(0, uncompressedData.Length), 0);
            lzma2Input = filteredRented.AsMemory(0, uncompressedData.Length);
        }

        try
        {

        // LZMA2 data, padding and check go behind the header room.
        output.Begin(MaxEncodedBlockSize(uncompressedData.Length, checkType));
        encoder.Encode(lzma2Input, output);
        int compressedLength = (int)output.Position - MaxBlockHeaderSize;

        // Padding for compressed data to 4-byte alignment
        int dataPadding = (4 - (compressedLength % 4)) % 4;
        for (int i = 0; i < dataPadding; i++)
            output.WriteByte(0);

        // Write check (over the ORIGINAL, pre-filter data per the XZ spec)
        int checkSize = XzConstants.GetCheckSize(checkType);
        if (checkSize > 0)
        {
            WriteCheck(output, checkType, uncompressedData.Span, checkSize);
        }

        // Build block header
        //   1 byte: header size / 4 - 1
        //   1 byte: block flags (filter count, has compressed size, has uncompressed size)
        //   VLI: compressed size
        //   VLI: uncompressed size
        //   [optional: VLI filter ID + VLI props size + props for the BCJ/Delta filter]
        //   VLI: filter ID (0x21 = LZMA2)
        //   VLI: filter props size (1)
        //   1 byte: LZMA2 dict size byte
        //   padding to 4-byte boundary
        //   4 bytes: CRC32

        using var headerStream = new MemoryStream();
        headerStream.WriteByte(0); // placeholder for size byte

        int numFilters = filterId != 0 ? 2 : 1;
        byte blockFlags = (byte)(numFilters - 1);
        blockFlags |= 0x40;     // has compressed size
        blockFlags |= 0x80;     // has uncompressed size (bit 7 should be set)
        headerStream.WriteByte(blockFlags);

        WriteMultibyteInt(headerStream, (ulong)compressedLength);
        WriteMultibyteInt(headerStream, (ulong)uncompressedData.Length);

        // Optional BCJ/Delta filter entry (must precede LZMA2 in the chain)
        if (filterId != 0)
        {
            WriteMultibyteInt(headerStream, filterId);
            WriteMultibyteInt(headerStream, (ulong)(filterProps?.Length ?? 0));
            if (filterProps is { Length: > 0 })
                headerStream.Write(filterProps, 0, filterProps.Length);
        }

        // Filter: LZMA2 (always last)
        WriteMultibyteInt(headerStream, XzConstants.FilterIdLzma2);
        WriteMultibyteInt(headerStream, 1); // props size
        headerStream.WriteByte(encoder.DictionarySizeByte);

        // Pad to 4-byte boundary (header includes size byte and CRC)
        int headerContentLen = (int)headerStream.Position;
        int totalHeaderSize = ((headerContentLen + 4 + 3) / 4) * 4; // round up to 4
        int paddingNeeded = totalHeaderSize - 4 - headerContentLen;
        for (int i = 0; i < paddingNeeded; i++)
            headerStream.WriteByte(0);

        // Set header size byte
        byte[] headerBytes = headerStream.ToArray();
        headerBytes[0] = (byte)(totalHeaderSize / 4 - 1);

        // Place the header, then its CRC32, right in front of the LZMA2 data
        byte[] buffer = output.Buffer;
        int start = MaxBlockHeaderSize - totalHeaderSize;
        headerBytes.CopyTo(buffer, start);
        Crc32.WriteLE(headerBytes, buffer.AsSpan(MaxBlockHeaderSize - 4, 4));

        // Unpadded size = header + compressed data + check (no padding included)
        long unpaddedSize = totalHeaderSize + compressedLength + checkSize;
        return (start, (int)output.Position - start, unpaddedSize);

        }
        finally
        {
            if (filteredRented != null)
                ArrayPool<byte>.Shared.Return(filteredRented);
        }
    }

    /// <summary>
    /// Encodes a single XZ block into <paramref name="buffer"/> (a new one when
    /// <c>null</c>) and writes it to <paramref name="output"/>.
    /// </summary>
    /// <returns>Tuple of (unpadded size, uncompressed size) for the index.</returns>
    public static (long unpaddedSize, long uncompressedSize) WriteBlock(
        Stream output, ReadOnlyMemory<byte> uncompressedData,
        Lzma2Encoder encoder, int checkType,
        ulong filterId = 0, byte[]? filterProps = null, BlockOutput? buffer = null)
    {
        buffer ??= new BlockOutput(MaxBlockHeaderSize + 4096);
        var (start, length, unpaddedSize) = EncodeBlock(
            uncompressedData, encoder, checkType, filterId, filterProps, buffer);
        output.Write(buffer.Buffer, start, length);
        return (unpaddedSize, uncompressedData.Length);
    }

    /// <summary>
    /// Encodes a single XZ block into <paramref name="buffer"/> and writes it to
    /// <paramref name="output"/> asynchronously.
    /// </summary>
    /// <returns>Tuple of (unpadded size, uncompressed size) for the index.</returns>
    public static async Task<(long unpaddedSize, long uncompressedSize)> WriteBlockAsync(
        Stream output, ReadOnlyMemory<byte> uncompressedData,
        Lzma2Encoder encoder, int checkType, ulong filterId, byte[]? filterProps,
        BlockOutput buffer, CancellationToken cancellationToken = default)
    {
        // Encoding is CPU-bound and stays sync
        var (start, length, unpaddedSize) = EncodeBlock(
            uncompressedData, encoder, checkType, filterId, filterProps, buffer);
        await output.WriteAsync(buffer.Buffer.AsMemory(start, length), cancellationToken).ConfigureAwait(false);
        return (unpaddedSize, uncompressedData.Length);
    }

    private static void WriteCheck(Stream output, int checkType, ReadOnlySpan<byte> data, int checkSize)
    {
        Span<byte> checkBuf = stackalloc byte[64];
        checkBuf = checkBuf[..checkSize];

        switch (checkType)
        {
            case XzConstants.CheckNone:
                break;
            case XzConstants.CheckCrc32:
                Crc32.WriteLE(data, checkBuf);
                break;
            case XzConstants.CheckCrc64:
                Crc64.WriteLE(data, checkBuf);
                break;
            case XzConstants.CheckSha256:
                Portable.Sha256(data, checkBuf);
                break;
            default:
                checkBuf.Clear(); // Unknown check — write zeros
                break;
        }

        output.Write(checkBuf);
    }

    private static void VerifyCheck(int checkType, ReadOnlySpan<byte> data, ReadOnlySpan<byte> expected)
    {
        switch (checkType)
        {
            case XzConstants.CheckNone:
                break;
            case XzConstants.CheckCrc32:
                if (!Crc32.Verify(data, expected))
                    throw new LzmaDataErrorException("XZ block CRC32 check failed.");
                break;
            case XzConstants.CheckCrc64:
                if (!Crc64.Verify(data, expected))
                    throw new LzmaDataErrorException("XZ block CRC64 check failed.");
                break;
            case XzConstants.CheckSha256:
                Span<byte> hash = stackalloc byte[32];
                Portable.Sha256(data, hash);
                if (!hash.SequenceEqual(expected[..32]))
                    throw new LzmaDataErrorException("XZ block SHA-256 check failed.");
                break;
            default:
                // Unknown check type — skip verification
                break;
        }
    }

    // Returns -1 once the output passes stopAbove or the copied bytes pass maxCopy, which
    // bounds buffering. maxCopy is stopAbove by default; a caller that must accept every valid
    // block passes its own, since a block may hold more bytes than it decodes to.
    private static long CopyLzma2Stream(Stream input, Stream output, long stopAbove = long.MaxValue, long? maxCopy = null)
    {
        long copyLimit = maxCopy ?? stopAbove;
        long uncompressedSize = 0;
        long copied = 0; // LZMA2 bytes copied: bounds memory even when chunks claim tiny outputs
        Span<byte> sizes = stackalloc byte[4];
        while (true)
        {
            int control = ReadRequiredByte(input, "Unexpected end of LZMA2 stream.");
            output.WriteByte((byte)control);
            if (control == 0)
                return uncompressedSize;

            if (control is 1 or 2)
            {
                int high = ReadRequiredByte(input, "Truncated LZMA2 chunk header.");
                int low = ReadRequiredByte(input, "Truncated LZMA2 chunk header.");
                output.WriteByte((byte)high);
                output.WriteByte((byte)low);
                int dataSize = (high << 8 | low) + 1;
                uncompressedSize = AddUncompressedSize(uncompressedSize, dataSize);
                CopyExact(input, output, dataSize);
                copied += 3 + dataSize;
                if (uncompressedSize > stopAbove || copied > copyLimit)
                    return -1;
                continue;
            }

            if (control < 0x80)
                throw new LzmaDataErrorException($"Invalid LZMA2 control byte: 0x{control:X2}.");

            ReadExact(input, sizes);
            output.Write(sizes);
            int chunkUncompressedSize = (((control & 0x1F) << 16)
                | (sizes[0] << 8) | sizes[1]) + 1;
            int compressedSize = ((sizes[2] << 8) | sizes[3]) + 1;
            uncompressedSize = AddUncompressedSize(uncompressedSize, chunkUncompressedSize);

            if (control >= 0xC0)
                output.WriteByte((byte)ReadRequiredByte(input, "Truncated LZMA2 properties."));
            CopyExact(input, output, compressedSize);
            copied += (control >= 0xC0 ? 6 : 5) + compressedSize;
            if (uncompressedSize > stopAbove || copied > copyLimit)
                return -1; // stopped at a chunk boundary; the caller streams the rest
        }
    }

    private static async ValueTask<(long CompressedSize, long UncompressedSize)> CopyLzma2StreamAsync(
        Stream input, Stream output, CancellationToken cancellationToken, long stopAbove = long.MaxValue)
    {
        long compressedSize = 0;
        long uncompressedSize = 0;
        byte[] oneByte = new byte[1];
        byte[] sizes = new byte[4];
        while (true)
        {
            await ReadExactAsync(input, oneByte, cancellationToken).ConfigureAwait(false);
            int control = oneByte[0];
            await output.WriteAsync(oneByte, cancellationToken).ConfigureAwait(false);
            compressedSize++;
            if (control == 0)
                return (compressedSize, uncompressedSize);

            if (control is 1 or 2)
            {
                await ReadExactAsync(input, sizes.AsMemory(0, 2), cancellationToken)
                    .ConfigureAwait(false);
                await output.WriteAsync(sizes.AsMemory(0, 2), cancellationToken).ConfigureAwait(false);
                compressedSize += 2;
                int dataSize = ((sizes[0] << 8) | sizes[1]) + 1;
                uncompressedSize = AddUncompressedSize(uncompressedSize, dataSize);
                await CopyExactAsync(input, output, dataSize, cancellationToken).ConfigureAwait(false);
                compressedSize += dataSize;
                if (uncompressedSize > stopAbove || compressedSize > stopAbove)
                    return (compressedSize, -1);
                continue;
            }

            if (control < 0x80)
                throw new LzmaDataErrorException($"Invalid LZMA2 control byte: 0x{control:X2}.");

            await ReadExactAsync(input, sizes, cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(sizes, cancellationToken).ConfigureAwait(false);
            compressedSize += 4;
            int chunkUncompressedSize = (((control & 0x1F) << 16)
                | (sizes[0] << 8) | sizes[1]) + 1;
            int chunkCompressedSize = ((sizes[2] << 8) | sizes[3]) + 1;
            uncompressedSize = AddUncompressedSize(uncompressedSize, chunkUncompressedSize);

            if (control >= 0xC0)
            {
                await ReadExactAsync(input, oneByte, cancellationToken).ConfigureAwait(false);
                await output.WriteAsync(oneByte, cancellationToken).ConfigureAwait(false);
                compressedSize++;
            }
            await CopyExactAsync(input, output, chunkCompressedSize, cancellationToken)
                .ConfigureAwait(false);
            compressedSize += chunkCompressedSize;
            if (uncompressedSize > stopAbove || compressedSize > stopAbove)
                return (compressedSize, -1); // stopped at a chunk boundary
        }
    }

    private static long GetLzma2UncompressedSize(ReadOnlySpan<byte> data, long stopAbove = long.MaxValue)
    {
        long uncompressedSize = ScanLzma2(data, stopAbove, out int end);
        if (end >= 0 && end != data.Length)
            throw new LzmaDataErrorException("Trailing data after the LZMA2 end marker.");
        return uncompressedSize;
    }

    /// <summary>
    /// Walks LZMA2 chunk headers in <paramref name="data"/> and sums the chunks'
    /// uncompressed sizes. <paramref name="end"/> is the offset just past the end
    /// marker, or -1 when the sum passed <paramref name="stopAbove"/> first.
    /// Bytes after the end marker are not examined.
    /// </summary>
    private static long ScanLzma2(ReadOnlySpan<byte> data, long stopAbove, out int end)
    {
        int pos = 0;
        long uncompressedSize = 0;
        end = -1;
        while (pos < data.Length)
        {
            int control = data[pos++];
            if (control == 0)
            {
                end = pos;
                return uncompressedSize;
            }

            if (control is 1 or 2)
            {
                EnsureAvailable(data, pos, 2, "Truncated LZMA2 chunk header.");
                int dataSize = ((data[pos] << 8) | data[pos + 1]) + 1;
                pos += 2;
                EnsureAvailable(data, pos, dataSize, "Truncated LZMA2 uncompressed chunk.");
                pos += dataSize;
                uncompressedSize = AddUncompressedSize(uncompressedSize, dataSize);
                if (uncompressedSize > stopAbove)
                    return uncompressedSize;
                continue;
            }

            if (control < 0x80)
                throw new LzmaDataErrorException($"Invalid LZMA2 control byte: 0x{control:X2}.");

            EnsureAvailable(data, pos, 4, "Truncated LZMA2 chunk header.");
            int chunkUncompressedSize = (((control & 0x1F) << 16)
                | (data[pos] << 8) | data[pos + 1]) + 1;
            int compressedSize = ((data[pos + 2] << 8) | data[pos + 3]) + 1;
            pos += 4;
            if (control >= 0xC0)
            {
                EnsureAvailable(data, pos, 1, "Truncated LZMA2 properties.");
                pos++;
            }
            EnsureAvailable(data, pos, compressedSize, "Truncated LZMA2 compressed chunk.");
            pos += compressedSize;
            uncompressedSize = AddUncompressedSize(uncompressedSize, chunkUncompressedSize);
            if (uncompressedSize > stopAbove)
                return uncompressedSize;
        }

        throw new LzmaDataErrorException("LZMA2 end marker is missing.");
    }

    private static long AddUncompressedSize(long total, int chunkSize)
    {
        if (total > Portable.ArrayMaxLength - chunkSize)
            throw new LzmaException(BlockTooLarge);
        return total + chunkSize;
    }

    private static void EnsureAvailable(ReadOnlySpan<byte> data, int position, int count, string message)
    {
        if ((uint)position > (uint)data.Length || count < 0 || count > data.Length - position)
            throw new LzmaDataErrorException(message);
    }

    private static int ReadRequiredByte(Stream stream, string message)
    {
        int value = stream.ReadByte();
        if (value < 0)
            throw new LzmaDataErrorException(message);
        return value;
    }

    /// <summary>
    /// Rejects a block whose buffered copy would outgrow its <see cref="MemoryStream"/>:
    /// past Array.MaxLength that throws "Stream was too long", an IOException that
    /// reads as a storage failure. The margin covers the LZMA2 chunk header or end
    /// marker written between copies.
    /// </summary>
    private static void EnsureBufferable(Stream buffer, int count)
    {
        if (buffer.Length + count > Portable.ArrayMaxLength - 8)
            throw new LzmaException(BlockTooLarge);
    }

    private static void CopyExact(Stream input, Stream output, int count)
    {
        EnsureBufferable(output, count);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(count, 65536));
        try
        {
            while (count > 0)
            {
                int read = input.Read(buffer, 0, Math.Min(count, buffer.Length));
                if (read == 0)
                    throw new LzmaDataErrorException("Unexpected end of LZMA2 chunk.");
                output.Write(buffer, 0, read);
                count -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static byte[] ReadToPooledBuffer(Stream input, int count, ArrayPool<byte> pool)
    {
        byte[] buffer = pool.Rent(Math.Max(1, Math.Min(count, 65536)));
        int offset = 0;
        try
        {
            while (offset < count)
            {
                if (offset == buffer.Length)
                {
                    int newSize = (int)Math.Min((long)count, (long)buffer.Length * 2);
                    byte[] larger = pool.Rent(newSize);
                    buffer.AsSpan(0, offset).CopyTo(larger);
                    pool.Return(buffer);
                    buffer = larger;
                }

                int read = input.Read(buffer, offset, Math.Min(count - offset, buffer.Length - offset));
                if (read == 0)
                    throw new LzmaDataErrorException("Unexpected end of XZ block data.");
                offset += read;
            }
            return buffer;
        }
        catch
        {
            pool.Return(buffer);
            throw;
        }
    }

    private static async ValueTask CopyExactAsync(
        Stream input, Stream output, int count, CancellationToken cancellationToken)
    {
        if (count == 0)
            return;

        EnsureBufferable(output, count);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(count, 65536));
        try
        {
            while (count > 0)
            {
                int read = await input.ReadAsync(
                    buffer.AsMemory(0, Math.Min(count, buffer.Length)), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    throw new LzmaDataErrorException("Unexpected end of stream.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
                count -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static long ToSupportedSize(ulong value, string fieldName)
    {
        if (value > (ulong)Portable.ArrayMaxLength)
            throw new LzmaException($"{fieldName} exceeds the supported block size.");
        return (long)value;
    }

    private static ulong ReadMultibyteInt(ReadOnlySpan<byte> buf, ref int pos)
    {
        ulong result = 0;
        int shift = 0;
        for (int byteIndex = 0; byteIndex < 9; byteIndex++)
        {
            if ((uint)pos >= (uint)buf.Length)
                throw new LzmaDataErrorException("Truncated multibyte integer.");
            byte b = buf[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                if (byteIndex > 0 && (b & 0x7F) == 0)
                    throw new LzmaDataErrorException("Non-canonical multibyte integer.");
                return result;
            }
            shift += 7;
        }
        throw new LzmaDataErrorException("Multibyte integer overflow.");
    }

    private static void WriteMultibyteInt(Stream output, ulong value)
    {
        while (value >= 0x80)
        {
            output.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        output.WriteByte((byte)value);
    }

    private static void ReadExact(Stream stream, Span<byte> buffer)
        => stream.ReadExact(buffer, "Unexpected end of stream.");

    private static ValueTask ReadExactAsync(
        Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
        => stream.ReadExactAsync(buffer, "Unexpected end of stream.", cancellationToken);
}
