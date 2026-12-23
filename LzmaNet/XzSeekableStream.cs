// SPDX-License-Identifier: 0BSD

using System.Buffers;
using System.Buffers.Binary;

using LzmaNet.Check;
using LzmaNet.Compatibility;
using LzmaNet.Xz;

namespace LzmaNet;

/// <summary>
/// A read-only, seekable stream over XZ compressed data, providing random access
/// to the uncompressed content without decompressing the whole file.
/// </summary>
/// <remarks>
/// <para>
/// The XZ index (parsed once from the end of the file) maps uncompressed positions
/// to blocks, so a <see cref="Seek"/> followed by <see cref="Read(Span{byte})"/>
/// decodes only the block containing the requested position. The most recently
/// decoded block is cached, making sequential and locality-friendly access patterns
/// cheap. Random access granularity is the XZ block size, so files compressed with
/// smaller blocks (e.g. <see cref="XzCompressOptions.BlockSize"/> = 1 MB) seek more
/// efficiently than single-block files, which require decoding the entire block.
/// </para>
/// <para>A cached block's check is verified before any of its data is returned. Blocks
/// whose decoded or compressed size is too large for one array (over 2,147,483,591
/// bytes) are not cached but decoded forward
/// through a dictionary-sized window. Their data is returned before their check is
/// verified at the block's end. A seek back that stays within the window's history (at
/// least a dictionary, unless the data resets it; for a filtered block, the current chunk)
/// is served from it, and one that goes further back decodes the block again from its start.</para>
/// <para>A read that throws leaves <see cref="Position"/> where it was.</para>
/// <para>Concatenated XZ streams (with optional stream padding) are supported.</para>
/// <para>This class is not thread-safe.</para>
/// <para>Usage example:</para>
/// <code>
/// using var xz = new XzSeekableStream(File.OpenRead("data.xz"));
/// xz.Position = 1_000_000;
/// int read = xz.Read(buffer);
/// </code>
/// </remarks>
public sealed class XzSeekableStream : Stream
{
    private readonly record struct BlockEntry(
        long CompressedOffset, long UncompressedOffset, long UncompressedSize, int CheckType, long UnpaddedSize);

    private readonly Stream _baseStream;
    private readonly bool _leaveOpen;
    private readonly long _maxBlockOutputSize;
    private readonly ArrayPool<byte> _pool; // XzDecompressOptions.BufferPool
    private readonly List<BlockEntry> _blocks = new();
    private readonly long _totalUncompressedSize;

    private long _position;
    private int _cachedBlockIndex = -1;
    private byte[]? _cachedBlockBuffer;
    private int _cachedBlockLength;
    private bool _disposed;

    // Blocks whose decoded or compressed size is above this are streamed (see StreamedBytesAt)
    // instead of cached: the cached path holds each of them in one array.
    private readonly long _maxCachedBlockSize;
    private XzStreamingBlockDecoder? _streaming;
    private int _streamingBlockIndex = -1;
    private long _chunkOffset;         // block offset of the decoder's current chunk
    private int _chunkStart, _chunkLength;

    /// <summary>
    /// Initializes a new <see cref="XzSeekableStream"/> over the specified seekable
    /// stream of XZ compressed data. The XZ index is parsed immediately.
    /// </summary>
    /// <param name="stream">A readable, seekable stream containing XZ data.</param>
    /// <param name="options">Decompression options; <see cref="XzDecompressOptions.MaxOutputSize"/>
    /// is applied per block. When <c>null</c>, uses defaults.</param>
    /// <param name="leaveOpen">If <c>true</c>, the underlying stream is not closed when this stream is disposed.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> is not readable and seekable.</exception>
    /// <exception cref="LzmaFormatException">The data is not in valid XZ format.</exception>
    /// <exception cref="LzmaDataErrorException">The XZ index or footer is corrupt.</exception>
    public XzSeekableStream(Stream stream, XzDecompressOptions? options = null, bool leaveOpen = false)
    {
        _baseStream = stream ?? throw new ArgumentNullException(nameof(stream));
        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("Random access requires a readable, seekable stream.", nameof(stream));

        var opts = options ?? XzDecompressOptions.Default;
        opts.Validate();
        _maxBlockOutputSize = opts.MaxOutputSize;
        _maxCachedBlockSize = Math.Min(opts.MaxCachedBlockSize, Portable.ArrayMaxLength);
        _pool = opts.BufferPool;
        _leaveOpen = leaveOpen;

        _totalUncompressedSize = ParseStreams();
    }

    /// <summary>Number of XZ blocks (the granularity of random access).</summary>
    public int BlockCount => _blocks.Count;

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanSeek => true;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => _totalUncompressedSize;

    /// <inheritdoc/>
    public override long Position
    {
        get => _position;
        set
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value));
            _position = value;
        }
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _totalUncompressedSize + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (target < 0)
            throw new IOException("Cannot seek before the beginning of the stream.");
        _position = target;
        return _position;
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        return Read(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc/>
#if !NETSTANDARD2_0
    public override int Read(Span<byte> buffer)
#else
    public int Read(Span<byte> buffer)
#endif
    {
        Portable.ThrowIfDisposed(_disposed, this);

        long start = _position;
        try
        {
            return ReadCore(buffer);
        }
        catch
        {
            // The caller cannot tell how much was read before the failure.
            _position = start;
            throw;
        }
    }

    private int ReadCore(Span<byte> buffer)
    {
        int totalCopied = 0;
        while (totalCopied < buffer.Length && _position < _totalUncompressedSize)
        {
            int blockIndex = FindBlock(_position);
            var entry = _blocks[blockIndex];
            long offsetInBlock = _position - entry.UncompressedOffset;
            ReadOnlySpan<byte> available = Math.Max(entry.UncompressedSize, entry.UnpaddedSize) > _maxCachedBlockSize
                ? StreamedBytesAt(blockIndex, offsetInBlock)
                : CachedBytesAt(blockIndex, (int)offsetInBlock);
            int toCopy = Math.Min(buffer.Length - totalCopied, available.Length);
            available[..toCopy].CopyTo(buffer.Slice(totalCopied));
            _position += toCopy;
            totalCopied += toCopy;
        }

        return totalCopied;
    }

    /// <summary>
    /// Finds the block containing the given uncompressed position (binary search).
    /// </summary>
    private int FindBlock(long position)
    {
        int lo = 0, hi = _blocks.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_blocks[mid].UncompressedOffset <= position)
                lo = mid;
            else
                hi = mid - 1;
        }
        return lo;
    }

    private void EnsureBlockDecoded(int blockIndex)
    {
        if (_cachedBlockIndex == blockIndex)
            return;

        // One block at a time in memory: each buffer, and a streamed block's window, can be about 2 GiB.
        EndStreaming();
        ReturnCachedBuffer();

        var entry = _blocks[blockIndex];
        _baseStream.Position = entry.CompressedOffset;
        if (!XzBlock.ReadBlockToBuffer(_baseStream, entry.CheckType, _pool,
                out byte[]? buffer, out int length,
                out long unpaddedSize, out long uncompressedSize, _maxBlockOutputSize,
                entry.UncompressedSize, entry.UnpaddedSize))
        {
            throw new LzmaDataErrorException("Expected an XZ block, found the index indicator.");
        }

        if (uncompressedSize != entry.UncompressedSize)
        {
            if (buffer != null)
                _pool.Return(buffer);
            throw new LzmaDataErrorException(
                $"XZ block size ({uncompressedSize}) does not match the index record ({entry.UncompressedSize}).");
        }

        if (unpaddedSize != entry.UnpaddedSize)
        {
            if (buffer != null)
                _pool.Return(buffer);
            throw UnpaddedSizeMismatch(unpaddedSize, entry);
        }

        _cachedBlockBuffer = buffer;
        _cachedBlockLength = length;
        _cachedBlockIndex = blockIndex;
    }

    // The next block's offset comes from this size: unchecked, a wrong record would only show up
    // as a confusing error in that block, or not at all.
    private static LzmaDataErrorException UnpaddedSizeMismatch(long actual, BlockEntry entry)
        => new($"XZ block's unpadded size ({actual}) does not match the index record ({entry.UnpaddedSize}).");

    private ReadOnlySpan<byte> CachedBytesAt(int blockIndex, int offset)
    {
        EnsureBlockDecoded(blockIndex);
        return _cachedBlockBuffer.AsSpan(offset, _cachedBlockLength - offset);
    }

    /// <summary>
    /// Returns a streamed block's decoded bytes from <paramref name="offset"/> on (at least
    /// one). Decodes forward from the current chunk, discarding what it passes. An offset
    /// before what the decoder still holds restarts the block, re-reading it from the base
    /// stream: an unfiltered block's window keeps at least a dictionary of output, a filtered
    /// one only its current chunk (keeping more filtered output is possible but not done).
    /// </summary>
    private ReadOnlySpan<byte> StreamedBytesAt(int blockIndex, long offset)
    {
        long blockSize = _blocks[blockIndex].UncompressedSize;
        try
        {
            if (_streamingBlockIndex != blockIndex
                || offset < Math.Min(_chunkOffset, _chunkOffset + _chunkLength - _streaming!.RetainedOutput))
                StartStreaming(blockIndex);
            while (offset >= _chunkOffset + _chunkLength)
            {
                _chunkOffset += _chunkLength;
                (_chunkStart, _chunkLength) = _streaming!.NextChunk();
                // At the last byte, read the end marker and verify the check now: a later read
                // may never come back to this block. That call leaves the chunk in Output.
                bool atEnd = _chunkOffset + _chunkLength == blockSize;
                if (_chunkLength < 0 || (atEnd && _streaming.NextChunk().Length >= 0))
                    throw new LzmaDataErrorException("XZ block size does not match the index record.");
                if (atEnd && _streaming.UnpaddedSize != _blocks[blockIndex].UnpaddedSize)
                    throw UnpaddedSizeMismatch(_streaming.UnpaddedSize, _blocks[blockIndex]);
            }
        }
        catch
        {
            EndStreaming(); // the next read restarts the block (and fails the same way)
            throw;
        }
        var decoder = _streaming!;
        int ahead = (int)(_chunkOffset + _chunkLength - offset); // bytes from offset to the decoded end
        if (decoder.RetainedOutput > 0) // unfiltered: the window ends with the decoded end
            return decoder.Window.AsSpan(decoder.RetainedOutput - ahead, ahead);
        return decoder.Output.AsSpan(_chunkStart + _chunkLength - ahead, ahead);
    }

    private void StartStreaming(int blockIndex)
    {
        var entry = _blocks[blockIndex];
        byte[]? spareWindow = _streaming?.Window, spareFiltered = _streaming?.FilteredBuffer;
        EndStreaming();
        ReturnCachedBuffer(); // one block at a time in memory
        _baseStream.Position = entry.CompressedOffset;
        byte[] header = XzBlock.ReadBlockHeaderBytes(_baseStream)
            ?? throw new LzmaDataErrorException("Expected an XZ block, found the index indicator.");
        var info = XzBlock.ParseBlockHeader(header);
        if (info.UncompressedSize >= 0 && info.UncompressedSize != entry.UncompressedSize)
            throw new LzmaDataErrorException(
                $"XZ block size ({info.UncompressedSize}) does not match the index record ({entry.UncompressedSize}).");
        // Declaring the index's size bounds the window and makes the decoder verify it.
        _streaming = new XzStreamingBlockDecoder(_baseStream, header.Length,
            info with { UncompressedSize = entry.UncompressedSize }, entry.CheckType, _maxBlockOutputSize,
            spareWindow, spareFiltered);
        _streamingBlockIndex = blockIndex;
    }

    // Exposed for tests: at most one of them is held at a time.
    internal bool HoldsCachedBlock => _cachedBlockBuffer != null;
    internal bool HoldsStreamedBlock => _streaming != null;

    private void EndStreaming()
    {
        _streaming?.Dispose();
        _streaming = null;
        _streamingBlockIndex = -1;
        _chunkOffset = 0;
        _chunkLength = 0;
    }

    /// <summary>
    /// Locates every block by walking the streams backward from the end of the
    /// file: footer → index → stream header, skipping stream padding.
    /// </summary>
    private long ParseStreams()
    {
        // Collected back-to-front, then offsets assigned front-to-back.
        var streamsBackward = new List<(long BlocksStart, int CheckType, List<(long unpadded, long uncompressed)> Records)>();

        long end = _baseStream.Length;
        Span<byte> footer = stackalloc byte[XzConstants.StreamFooterSize];
        Span<byte> header = stackalloc byte[XzConstants.StreamHeaderSize];

        while (end > 0)
        {
            if (end < XzConstants.StreamHeaderSize + XzConstants.StreamFooterSize)
                throw new LzmaFormatException("Truncated XZ stream.");

            // Skip stream padding (runs of 4 zero bytes) before the footer.
            _baseStream.Position = end - 4;
            Span<byte> four = footer[..4];
            ReadExact(_baseStream, four);
            if (four[0] == 0 && four[1] == 0 && four[2] == 0 && four[3] == 0)
            {
                end -= 4;
                continue;
            }

            // Parse the stream footer.
            _baseStream.Position = end - XzConstants.StreamFooterSize;
            ReadExact(_baseStream, footer);
            if (footer[10] != 0x59 || footer[11] != 0x5A) // "YZ"
                throw new LzmaFormatException("Missing XZ stream footer magic.");
            if (!Crc32.Verify(footer.Slice(4, 6), footer[..4]))
                throw new LzmaDataErrorException("XZ stream footer CRC32 mismatch.");
            if (footer[8] != 0x00 || (footer[9] & 0xF0) != 0)
                throw new LzmaFormatException("Unsupported XZ stream flags in footer.");
            int checkType = footer[9] & 0x0F;
            long indexSize = ((long)BinaryPrimitives.ReadUInt32LittleEndian(footer.Slice(4, 4)) + 1) * 4;

            // Parse the index.
            long indexPos = end - XzConstants.StreamFooterSize - indexSize;
            if (indexPos < XzConstants.StreamHeaderSize)
                throw new LzmaDataErrorException("XZ index position is out of range.");
            _baseStream.Position = indexPos;
            if (_baseStream.ReadByte() != 0x00)
                throw new LzmaDataErrorException("Missing XZ index indicator.");
            long actualIndexSize = XzIndex.ReadIndex(_baseStream, out var records, indexSize);
            if (actualIndexSize != indexSize)
                throw new LzmaDataErrorException(
                    $"XZ footer backward size ({indexSize}) does not match index size ({actualIndexSize}).");

            // Locate the stream start and validate its header.
            long blocksTotal = 0;
            foreach (var (unpadded, _) in records)
            {
                if (unpadded <= 0)
                    throw new LzmaDataErrorException("Invalid unpadded size in XZ index.");
                blocksTotal += (unpadded + 3) & ~3L;
            }

            long streamStart = indexPos - blocksTotal - XzConstants.StreamHeaderSize;
            if (streamStart < 0)
                throw new LzmaDataErrorException("XZ block sizes exceed the stream extent.");
            _baseStream.Position = streamStart;
            ReadExact(_baseStream, header);
            int headerCheckType = XzHeader.ReadStreamHeader(header);
            if (headerCheckType != checkType)
                throw new LzmaDataErrorException("XZ stream header/footer check type mismatch.");

            streamsBackward.Add((streamStart + XzConstants.StreamHeaderSize, checkType, records));
            end = streamStart;
        }

        // Assign global offsets front-to-back (streams were collected backward).
        long uncompressedOffset = 0;
        for (int s = streamsBackward.Count - 1; s >= 0; s--)
        {
            var (blocksStart, checkType, records) = streamsBackward[s];
            long compressedOffset = blocksStart;
            foreach (var (unpadded, uncompressed) in records)
            {
                // Zero-size blocks contribute no content — exclude them from the
                // position map (they would stall the read loop).
                if (uncompressed > 0)
                    _blocks.Add(new BlockEntry(compressedOffset, uncompressedOffset, uncompressed, checkType, unpadded));
                compressedOffset += (unpadded + 3) & ~3L;
                uncompressedOffset += uncompressed;
            }
        }

        return uncompressedOffset;
    }

    private static void ReadExact(Stream stream, Span<byte> buffer)
        => stream.ReadExact(buffer, "Unexpected end of XZ stream.");

    private void ReturnCachedBuffer()
    {
        if (_cachedBlockBuffer != null)
        {
            _pool.Return(_cachedBlockBuffer);
            _cachedBlockBuffer = null;
            _cachedBlockIndex = -1;
            _cachedBlockLength = 0;
        }
    }

    /// <inheritdoc/>
    public override void Flush() { }

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                ReturnCachedBuffer();
                EndStreaming();
                if (!_leaveOpen)
                    _baseStream.Dispose();
            }
            _disposed = true;
        }
        base.Dispose(disposing);
    }
}
