// SPDX-License-Identifier: 0BSD

using System.Buffers;

using LzmaNet.LZ;
using LzmaNet.Lzma;

using LzmaNet.Compatibility;

namespace LzmaNet.Lzma2;

/// <summary>
/// LZMA2 encoder. Splits input into chunks and encodes each using LZMA or stores
/// uncompressed, with appropriate LZMA2 control headers.
/// </summary>
internal sealed class Lzma2Encoder : IDisposable
{
    private readonly LzmaEncoderProperties _props;
    private readonly LzmaEncoder _encoder;

    /// <summary>
    /// Gets the LZMA2 dictionary size property byte for XZ headers.
    /// </summary>
    public byte DictionarySizeByte { get; }

    /// <inheritdoc cref="LzmaEncoder.MatchFinderBufferLength"/>
    internal int MatchFinderBufferLength => _encoder.MatchFinderBufferLength;

    /// <summary>
    /// Where blocks get a CPU to run their match finder on a thread of its own, or <c>null</c>
    /// (see <see cref="LzmaEncoder.FinderThreads"/>). The thread never outlives
    /// <see cref="Encode"/>.
    /// </summary>
    public FinderThreadBudget? FinderThreads
    {
        get => _encoder.FinderThreads;
        set => _encoder.FinderThreads = value;
    }

    /// <inheritdoc cref="LzmaEncoder.FinderThreadRunning"/>
    internal bool FinderThreadRunning => _encoder.FinderThreadRunning;

    /// <inheritdoc cref="LzmaEncoder.FinderThreadsStarted"/>
    internal int FinderThreadsStarted => _encoder.FinderThreadsStarted;

    /// <summary>
    /// Creates a new LZMA2 encoder with the given properties.
    /// </summary>
    public Lzma2Encoder(LzmaEncoderProperties props)
    {
        _props = props;
        DictionarySizeByte = EncodeDictSize(props.DictionarySize);
        // Rents the match-finder tables on the constructing thread, not the first Encode's:
        // XzCompressStream builds encoders on the caller's thread and returns one encoder's
        // tables there for the next stream, which finds them only if it rents there too.
        _encoder = new LzmaEncoder(props);
    }

    /// <summary>
    /// Encodes the input data as a complete LZMA2 stream.
    /// The dictionary carries across chunks (like xz): the first chunk performs a
    /// full reset (0xE0 / 0x01) and later chunks continue with control 0x80, so
    /// matches can reference data up to a full dictionary behind the current
    /// position. A chunk holds up to 2 MiB of input or 64 KiB of output, whichever
    /// comes first (see <see cref="LzmaEncoder.EncodeLzma2Chunk"/>).
    /// </summary>
    /// <param name="input">Uncompressed data.</param>
    /// <param name="output">Stream to write LZMA2 data to.</param>
    public void Encode(ReadOnlyMemory<byte> input, Stream output)
    {
        var span = input.Span;
        int pos = 0;
        int remaining = input.Length;

        // Reuse a single MemoryStream across chunks to avoid per-chunk allocation
        using var compressedStream = new MemoryStream(LzmaEncoder.Lzma2MaxCompressed);

        try
        {
            _encoder.BeginLzma2Block(span);

            bool firstChunk = true;      // block start: dictionary reset must be signaled
            bool propsSent = false;      // properties byte sent in this block yet?
            bool needStateReset = false; // required after a stored-uncompressed chunk

            while (remaining > 0)
            {
                if (needStateReset)
                    _encoder.ResetState();

                compressedStream.SetLength(0);
                long written = _encoder.EncodeLzma2Chunk(span, pos, compressedStream, out int thisChunk);
                int compressedLen = (int)compressedStream.Length;
                // Never happens (see the chunk stops in LzmaEncoder), but the header would silently
                // store a truncated size and the file would be corrupt.
                if (written > LzmaEncoder.Lzma2MaxCompressed)
                    throw new InvalidOperationException("An LZMA2 chunk exceeded 64 KiB of compressed data.");

                if (written >= 0 && compressedLen < thisChunk)
                {
                    // LZMA chunk. Reset bits: 3 = dict+state+props (block start),
                    // 2 = state+props, 1 = state only, 0 = continuation.
                    int resetBits = firstChunk ? 3 : needStateReset ? (propsSent ? 1 : 2) : 0;
                    WriteLzmaChunk(output, span.Slice(pos, thisChunk),
                        compressedStream.GetBuffer().AsSpan(0, compressedLen), resetBits);
                    propsSent |= resetBits >= 2;
                    needStateReset = false;
                }
                else
                {
                    // Store uncompressed. The encoder's probability state has diverged
                    // from what the decoder sees (the LZMA output was discarded), and
                    // the LZMA2 spec requires a state reset on the next LZMA chunk
                    // after an uncompressed chunk anyway.
                    WriteUncompressedChunk(output, span.Slice(pos, thisChunk), dictReset: firstChunk);
                    needStateReset = true;
                }

                firstChunk = false;
                pos += thisChunk;
                remaining -= thisChunk;
            }
        }
        finally
        {
            _encoder.EndLzma2Block();
        }

        // End marker
        output.WriteByte(0x00);
    }

    private void WriteLzmaChunk(Stream output, ReadOnlySpan<byte> uncompressed,
                                 ReadOnlySpan<byte> compressed, int resetBits)
    {
        int uncompSize = uncompressed.Length - 1; // stored as size-1
        int compSize = compressed.Length - 1;     // stored as size-1

        byte control = (byte)(0x80 | (resetBits << 5) | ((uncompSize >> 16) & 0x1F));

        output.WriteByte(control);

        // Uncompressed size (16 bits remaining)
        output.WriteByte((byte)(uncompSize >> 8));
        output.WriteByte((byte)uncompSize);

        // Compressed size (16 bits)
        output.WriteByte((byte)(compSize >> 8));
        output.WriteByte((byte)compSize);

        // Properties byte only when the control announces new properties
        if (resetBits >= 2)
            output.WriteByte(_props.PropertiesByte);

        // Compressed data
        output.Write(compressed);
    }

    private static void WriteUncompressedChunk(Stream output, ReadOnlySpan<byte> data, bool dictReset)
    {
        // Write in segments of up to 64KB (LZMA2 uncompressed chunk limit)
        int pos = 0;
        while (pos < data.Length)
        {
            int segSize = Math.Min(data.Length - pos, 0x10000); // 64KB max per uncompressed chunk
            int sizeVal = segSize - 1; // stored as size-1

            // Control byte: 0x01 resets the dictionary (block start only);
            // 0x02 continues the dictionary.
            output.WriteByte((byte)(dictReset && pos == 0 ? 0x01 : 0x02));

            // Data size (16 bits)
            output.WriteByte((byte)(sizeVal >> 8));
            output.WriteByte((byte)sizeVal);

            // Data
            output.Write(data.Slice(pos, segSize));
            pos += segSize;
        }
    }

    /// <summary>
    /// Encodes a dictionary size value into the single-byte format used in XZ block headers.
    /// </summary>
    internal static byte EncodeDictSize(int dictSize)
    {
        if (dictSize <= 4096) return 0;

        // Find the encoding: bit_i such that 2^bit_i or 2^bit_i + 2^(bit_i-1) >= dictSize
        for (int i = 1; i <= 38; i++)
        {
            int logBase = 12 + i / 2;
            if (logBase >= 31) return 40;
            int val = (i & 1) == 0
                ? 1 << logBase
                : (1 << logBase) + (1 << (logBase - 1));
            if (val >= dictSize)
                return (byte)i;
        }
        return 40;
    }

    /// <summary>
    /// Decodes a dictionary size byte from XZ block headers. Sizes of 2 GiB and
    /// more (valid up to 4 GiB - 1) are returned as <see cref="int.MaxValue"/>:
    /// decode windows are capped by the output and Array.MaxLength anyway, so the
    /// excess is never used.
    /// </summary>
    internal static int DecodeDictSize(byte encoded)
    {
        if (encoded == 0) return 4096;
        if (encoded > 40) throw new LzmaDataErrorException("Invalid LZMA2 dictionary size byte.");

        int logBase = 12 + encoded / 2;
        long value = (encoded & 1) == 0
            ? 1L << logBase
            : (1L << logBase) + (1L << (logBase - 1));
        return (int)Math.Min(value, int.MaxValue);
    }

    public void Dispose()
    {
        _encoder.Dispose();
    }
}