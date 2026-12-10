// SPDX-License-Identifier: 0BSD

using System.Runtime.CompilerServices;

using LzmaNet.Compatibility;

namespace LzmaNet.RangeCoder;

/// <summary>
/// LZMA range decoder. Decodes bits from a range-coded bitstream
/// using adaptive probability models with 11-bit precision.
/// Implemented as a ref struct over a <see cref="ReadOnlySpan{T}"/> so the
/// hot decode loop avoids the <see cref="ReadOnlyMemory{T}.Span"/> conversion
/// cost on every normalization.
/// </summary>
internal ref struct RangeDecoder
{
    internal const int kNumBitModelTotalBits = 11;
    internal const uint kBitModelTotal = 1u << kNumBitModelTotalBits;
    internal const int kNumMoveBits = 5;
    private const uint kTopValue = 1u << 24;

    private uint _range;
    private uint _code;
    private ReadOnlySpan<byte> _buffer;
    private int _pos;

    /// <summary>Current position in the input buffer.</summary>
    public readonly int Position => _pos;

    /// <summary>The input buffer being decoded.</summary>
    internal readonly ReadOnlySpan<byte> Buffer => _buffer;

    /// <summary>Current range (for decoders that lift the state into locals).</summary>
    internal readonly uint Range => _range;

    /// <summary>Current code (for decoders that lift the state into locals).</summary>
    internal readonly uint Code => _code;

    /// <summary>
    /// Stores state that a decoder lifted into locals (see <see cref="Range"/>,
    /// <see cref="Code"/>, <see cref="Position"/>) back into this coder.
    /// </summary>
    internal void SetState(uint range, uint code, int pos)
    {
        _range = range;
        _code = code;
        _pos = pos;
    }

    /// <summary>
    /// Initializes the range decoder from input data. Reads the initial 5 bytes.
    /// The first byte must be 0x00.
    /// </summary>
    public void Init(ReadOnlyMemory<byte> input, int offset)
    {
        Init(input.Span, offset);
    }

    /// <summary>
    /// Initializes the range decoder from input data. Reads the initial 5 bytes.
    /// The first byte must be 0x00.
    /// </summary>
    public void Init(ReadOnlySpan<byte> input, int offset)
    {
        if (input.Length - offset < 5)
            throw new LzmaDataErrorException("Truncated range coder init sequence.");

        _buffer = input;
        _pos = offset;

        if (input[_pos] != 0x00)
            throw new LzmaDataErrorException("Invalid range decoder initial byte.");

        _pos++;
        ReadInitCode(input);
    }

    /// <summary>
    /// Initializes the range decoder from a MicroLZMA frame, whose first byte holds
    /// the bitwise-negated LZMA properties byte in place of the range coder's 0x00
    /// byte. That byte is skipped unchecked (the caller decodes it); liblzma's
    /// <c>microlzma_decoder.c</c> feeds its LZMA decoder a dummy 0x00 byte instead.
    /// Reads the initial 5 bytes.
    /// </summary>
    public void InitMicroLzma(ReadOnlySpan<byte> input)
    {
        if (input.Length < 5)
            throw new LzmaDataErrorException("Truncated range coder init sequence.");

        _buffer = input;
        _pos = 1;
        ReadInitCode(input);
    }

    private void ReadInitCode(ReadOnlySpan<byte> input)
    {
        _code = 0;
        _range = 0xFFFFFFFF;
        for (int i = 0; i < 4; i++)
            _code = (_code << 8) | input[_pos++];
    }

    /// <summary>
    /// Initializes the range decoder reading from a span with an external position tracker.
    /// </summary>
    public void Init(ReadOnlySpan<byte> input, ref int offset)
    {
        Init(input, offset);
        offset += 5;
    }

    /// <summary>
    /// Sets the buffer for continued decoding after Init with an external position tracker.
    /// </summary>
    public void SetBuffer(ReadOnlyMemory<byte> input, int pos)
    {
        _buffer = input.Span;
        _pos = pos;
    }

    /// <summary>
    /// Sets the buffer for continued decoding after Init with an external position tracker.
    /// </summary>
    public void SetBuffer(ReadOnlySpan<byte> input, int pos)
    {
        _buffer = input;
        _pos = pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Normalize()
    {
        if (_range < kTopValue)
        {
            if ((uint)_pos >= (uint)_buffer.Length)
                throw new LzmaDataErrorException("Unexpected end of range-coded data.");
            _range <<= 8;
            _code = (_code << 8) | _buffer[_pos++];
        }
    }

    /// <summary>
    /// Decodes a single bit using an adaptive probability model.
    /// Probability represents P(bit = 0) with 11-bit precision.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint DecodeBit(ref ushort prob)
    {
        uint bound = (_range >> kNumBitModelTotalBits) * prob;
        if (_code < bound)
        {
            _range = bound;
            prob += (ushort)((kBitModelTotal - prob) >> kNumMoveBits);
            Normalize();
            return 0;
        }
        else
        {
            _code -= bound;
            _range -= bound;
            prob -= (ushort)(prob >> kNumMoveBits);
            Normalize();
            return 1;
        }
    }

    /// <summary>
    /// Decodes bits using a fixed 0.5 probability (direct bits, no model adaptation).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint DecodeDirectBits(int numBits)
    {
        uint result = 0;
        for (int i = numBits; i > 0; i--)
        {
            _range >>= 1;
            uint t = (_code - _range) >> 31; // 1 if code < range, 0 otherwise
            _code -= _range & (t - 1); // subtract range if t == 0
            result = (result << 1) | (1 - t);
            Normalize();
        }
        return result;
    }

    /// <summary>
    /// Decodes a bit tree of the given number of bits. Returns a value in [0, 2^numBits).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint DecodeBitTree(ushort[] probs, int probsOffset, int numBits)
    {
        uint symbol = 1;
        for (int i = 0; i < numBits; i++)
            symbol = (symbol << 1) | DecodeBit(ref probs[probsOffset + symbol]);
        return symbol - (1u << numBits);
    }

    /// <summary>
    /// Decodes a bit tree rooted at <paramref name="probsBase"/> without per-access
    /// array bounds checks. The caller guarantees 2^numBits probabilities exist.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint DecodeBitTree(ref ushort probsBase, int numBits)
    {
        uint symbol = 1;
        for (int i = 0; i < numBits; i++)
            symbol = (symbol << 1) | DecodeBit(ref Unsafe.Add(ref probsBase, (int)symbol));
        return symbol - (1u << numBits);
    }

    /// <summary>
    /// Decodes a reverse bit tree. Returns a value in [0, 2^numBits).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint DecodeReverseBitTree(ushort[] probs, int probsOffset, int numBits)
    {
        uint symbol = 1;
        uint result = 0;
        for (int i = 0; i < numBits; i++)
        {
            uint bit = DecodeBit(ref probs[probsOffset + symbol]);
            symbol = (symbol << 1) | bit;
            result |= bit << i;
        }
        return result;
    }

    /// <summary>
    /// Decodes a reverse bit tree rooted at <paramref name="probsBase"/> without per-access
    /// array bounds checks. The caller guarantees 2^numBits probabilities exist.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint DecodeReverseBitTree(ref ushort probsBase, int numBits)
    {
        uint symbol = 1;
        uint result = 0;
        for (int i = 0; i < numBits; i++)
        {
            uint bit = DecodeBit(ref Unsafe.Add(ref probsBase, (int)symbol));
            symbol = (symbol << 1) | bit;
            result |= bit << i;
        }
        return result;
    }

    /// <summary>
    /// Checks if the decoder has finished correctly (code should be 0).
    /// </summary>
    public readonly bool IsFinished => _code == 0;

    /// <summary>
    /// Ends a chunk whose uncompressed size is known: performs the final
    /// normalization (which may consume one more input byte) and verifies that the
    /// range coder reached the finished state. Mirrors liblzma's end-of-chunk handling
    /// in <c>lzma_decoder.c</c> (SEQ_NORMALIZE followed by <c>rc_is_finished</c>), which
    /// LZMA2 relies on to prove a chunk consumed exactly its declared compressed size.
    /// </summary>
    public void FinishChunk()
    {
        Normalize();
        if (_code != 0)
            throw new LzmaDataErrorException("LZMA chunk did not end in a valid range coder state.");
    }

    /// <summary>
    /// Initializes an array of probability values to their default (0.5 probability).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void InitProbs(ushort[] probs)
    {
        const ushort kProbInitValue = (ushort)(kBitModelTotal >> 1); // 1024
        Portable.Fill(probs, kProbInitValue);
    }

    /// <summary>
    /// Initializes a segment of probability values to their default.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void InitProbs(ushort[] probs, int offset, int count)
    {
        const ushort kProbInitValue = (ushort)(kBitModelTotal >> 1);
        Portable.Fill(probs, kProbInitValue, offset, count);
    }
}
