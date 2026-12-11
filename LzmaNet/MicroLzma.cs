// SPDX-License-Identifier: 0BSD

using LzmaNet.Lzma;
using LzmaNet.RangeCoder;

namespace LzmaNet;

/// <summary>
/// Encodes and decodes the MicroLZMA format, the LZMA1 variant used by the EROFS file
/// system and produced by liblzma's <c>lzma_microlzma_encoder</c>.
/// </summary>
/// <remarks>
/// <para>
/// A MicroLZMA frame is a raw LZMA1 range-coded stream whose first byte (always 0x00
/// in plain LZMA) is replaced with the bitwise negation of the LZMA properties byte
/// (lc/lp/pb). It has no header, no size fields and no end marker: the caller stores
/// the compressed size (the frame length), the uncompressed size and the dictionary
/// size separately, as EROFS does in its on-disk metadata.
/// </para>
/// <para>
/// Encoding fills a fixed-size output with as much input as fits, like liblzma's
/// <c>lzma_microlzma_encoder</c>; see <see cref="MicroLzmaEncoder"/>, which reuses its
/// allocations across calls. Decoding follows liblzma's <c>lzma_microlzma_decoder</c>
/// and the Linux kernel's <c>xz_dec_microlzma_run</c>.
/// </para>
/// </remarks>
public static class MicroLzma
{
    /// <summary>
    /// Encodes as much of <paramref name="input"/> as fits in <paramref name="output"/>
    /// as one MicroLZMA frame. For many frames, use a <see cref="MicroLzmaEncoder"/>
    /// instead: it reuses its allocations.
    /// </summary>
    /// <param name="input">The data to encode; the frame covers a prefix of it.</param>
    /// <param name="output">Receives the frame; its length is the size limit. At
    /// least 6 bytes.</param>
    /// <param name="options">Encoder settings, or null for the defaults.</param>
    /// <param name="bytesConsumed">How many bytes of <paramref name="input"/> the frame encodes.</param>
    /// <returns>The frame length.</returns>
    /// <remarks>See <see cref="MicroLzmaEncoder.Encode"/> for the details.</remarks>
    /// <exception cref="ArgumentException"><paramref name="output"/> is shorter than 6 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    public static int Encode(ReadOnlySpan<byte> input, Span<byte> output,
                             MicroLzmaOptions? options, out int bytesConsumed)
    {
        using var encoder = new MicroLzmaEncoder(options);
        return encoder.Encode(input, output, out bytesConsumed);
    }

    /// <summary>
    /// Decodes one MicroLZMA frame into <paramref name="output"/>.
    /// </summary>
    /// <param name="input">The whole frame: exactly the compressed bytes the encoder
    /// produced, no more.</param>
    /// <param name="output">Receives the decoded bytes. Its length is the
    /// uncompressed size to decode. It also serves as the dictionary window, so no
    /// other buffer is allocated for the dictionary.</param>
    /// <param name="dictionarySize">The dictionary size the frame was encoded with.
    /// A match reaching further back than this is a data error. As in liblzma, values
    /// below 4096 are treated as 4096 and others are rounded up to a multiple of 16.
    /// A MicroLZMA frame does not record its dictionary size, so it must be stored
    /// elsewhere (EROFS keeps it in the superblock). When it is not known, the
    /// uncompressed size is a safe value to pass.</param>
    /// <param name="exactSize">
    /// <see langword="true"/> (the default) when <paramref name="output"/>'s length is
    /// the frame's exact uncompressed size: the frame must then decode to exactly that
    /// many bytes and end exactly at the end of <paramref name="input"/>.
    /// <see langword="false"/> when the frame may decode to more than
    /// <paramref name="output"/>'s length: decoding stops once the output is full and
    /// the rest of the frame is not read or checked (liblzma's
    /// <c>uncomp_size_is_exact = false</c>; the kernel's partial decoding in EROFS).
    /// </param>
    /// <returns>The number of bytes written to <paramref name="output"/>, which on
    /// success is always <paramref name="output"/>'s length.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dictionarySize"/>
    /// is negative.</exception>
    /// <exception cref="LzmaDataErrorException">The frame is corrupt or truncated, its
    /// properties byte is invalid (lc + lp must be at most 4, pb at most 4), it uses a
    /// distance beyond the dictionary size, or, with <paramref name="exactSize"/>, it
    /// does not decode to exactly <paramref name="output"/>'s length or has bytes left
    /// over.</exception>
    public static int Decode(ReadOnlySpan<byte> input, Span<byte> output,
                             int dictionarySize, bool exactSize = true)
    {
        if (dictionarySize < 0)
            throw new ArgumentOutOfRangeException(nameof(dictionarySize),
                "Dictionary size must not be negative.");

        if (input.IsEmpty)
            throw new LzmaDataErrorException("MicroLZMA frame is empty.");

        // The first byte is the negated properties byte. liblzma's
        // lzma_lzma_lclppb_decode and the kernel's lzma_props both reject
        // lc + lp > 4, the LZMA2 limit, even though LZMA1 itself allows more.
        byte props = (byte)~input[0];
        if (!LzmaConstants.DecodeProperties(props, out int lc, out int lp, out int pb)
            || lc + lp > 4)
        {
            throw new LzmaDataErrorException("Invalid MicroLZMA properties byte.");
        }

        var decoder = new LzmaDecoder(lc, lp, pb)
        {
            DictionarySizeLimit = EffectiveDictionarySize(dictionarySize),
        };

        var rc = new RangeDecoder();
        rc.InitMicroLzma(input);

        int outPos = 0;
        if (exactSize)
        {
            decoder.DecodeChunk(ref rc, output, ref outPos, 0, output.Length);

            // As in liblzma: finish the range coder, then require that the frame's
            // compressed size was used up exactly.
            rc.FinishChunk();
            if (rc.Position != input.Length)
                throw new LzmaDataErrorException("MicroLZMA frame has data after its end.");
        }
        else
        {
            decoder.DecodePrefix(ref rc, output, ref outPos, 0, output.Length);
        }

        return outPos;
    }

    /// <summary>
    /// The dictionary size liblzma's LZ decoder actually uses for a requested size:
    /// at least 4096, rounded up to a multiple of 16 (<c>lz_decoder.c</c>).
    /// </summary>
    internal static int EffectiveDictionarySize(int dictionarySize)
    {
        if (dictionarySize < 4096)
            return 4096;
        if (dictionarySize > int.MaxValue - 15)
            return int.MaxValue;
        return (dictionarySize + 15) & ~15;
    }
}
