// SPDX-License-Identifier: 0BSD

// Ported from liblzma/simple/x86.c (Igor Pavlov, Lasse Collin), XZ Utils 5.8.5

using System.Buffers.Binary;

namespace LzmaNet.Filters;

/// <summary>
/// BCJ filter for x86 (32-bit and 64-bit) binaries.
/// Converts relative addresses in CALL (E8) and JMP (E9) instructions to absolute.
/// Filter ID: 0x04. Properties: optional 4-byte start offset (default 0).
/// </summary>
/// <remarks>
/// <para>
/// Only CALL/JMP rel32 instructions whose displacement is within ±16 MiB
/// (most significant byte 0x00 or 0xFF) are converted. When a candidate is
/// skipped, the byte it would have used as its most significant byte must not
/// become 0x00 or 0xFF through a later conversion, or the decoder would pair
/// it with the skipped E8/E9. Such protected bytes are tracked in the low bits
/// of <see cref="_prevMask"/>: bit 3 means "the byte at offset 4 from the
/// current position is protected", and the mask shifts right by one per byte
/// advanced, so bits 0–2 cover the previous three candidates.
/// </para>
/// <para>
/// A conversion goes ahead with no protected byte, or with exactly one whose
/// original value isn't 0x00/0xFF. If the converted value would turn that
/// byte into 0x00/0xFF, the low bytes up to and including it are inverted and
/// the program counter is applied once more, which the reverse conversion
/// undoes. See the long comment in liblzma's x86.c for the derivation.
/// </para>
/// <para>
/// This is the XZ Utils 5.8.5 rewrite. Its output is byte-identical to the
/// earlier algorithm, but it keeps no position state between calls: callers
/// pass each buffer's stream position and continue with the bytes the
/// previous call left unprocessed.
/// </para>
/// </remarks>
internal sealed class X86Filter : IBcjFilter
{
    private uint _prevMask;

    public int Encode(Span<byte> buffer, uint startPos) => Code(buffer, startPos, isEncoder: true);
    public int Decode(Span<byte> buffer, uint startPos) => Code(buffer, startPos, isEncoder: false);

    private int Code(Span<byte> buffer, uint nowPos, bool isEncoder)
    {
        if (buffer.Length <= 4)
            return 0;

        // Candidates start at [0, size); each needs four bytes after it.
        int size = buffer.Length - 4;

        // The rel32 displacement is relative to the next instruction.
        nowPos += 5;

        uint prevMask = _prevMask;

        // prevMask is correct for buffer[prevPos]; it is shifted lazily.
        int prevPos = 0;

        int i;
        for (i = 0; i < size; ++i)
        {
            // Look for CALL (0xE8) or JMP (0xE9), five bytes per bounds check:
            // with i < size, buffer[i + 4] is always in range.
            while ((buffer[i] & 0xFE) != 0xE8
                && (buffer[++i] & 0xFE) != 0xE8
                && (buffer[++i] & 0xFE) != 0xE8
                && (buffer[++i] & 0xFE) != 0xE8
                && (buffer[++i] & 0xFE) != 0xE8
                && ++i < size)
            {
            }

            if (i >= size)
            {
                // The unrolled scan can step up to four bytes past size; clamp
                // so the return value matches a byte-by-byte scan.
                i = size;
                break;
            }

            // Bring prevMask up to date: shift by the distance from the
            // previous candidate. Only bits 0–3 can be set, so a distance
            // above 3 clears it.
            int distance = i - prevPos;
            prevMask = distance > 3 ? 0 : prevMask >> distance;
            prevPos = i;

            // Convert only a ±16 MiB displacement, and only if no candidate
            // was skipped in the previous three bytes, or exactly one was and
            // the byte it protects isn't 0x00/0xFF.
            if (TestMsByte(buffer[i + 4])
                && (prevMask == 0
                    || (prevMask <= 4 && prevMask != 3
                        && !TestMsByte(buffer[i + 1 + (int)(prevMask >> 1)]))))
            {
                Span<byte> operand = buffer.Slice(i + 1, 4);
                uint src = BinaryPrimitives.ReadUInt32LittleEndian(operand);

                uint pc = nowPos + (uint)i;
                if (!isEncoder)
                    pc = 0U - pc;

                uint dest = src + pc;

                if (prevMask != 0)
                {
                    // Keep the protected byte off 0x00/0xFF. This works because
                    // its original value in src isn't 0x00/0xFF.
                    int j = (int)((prevMask & 6) << 2);
                    if (TestMsByte(dest >> j))
                    {
                        dest ^= (0x100U << j) - 1;
                        dest += pc;
                    }
                }

                // Sign-extend bit 24 into the most significant byte.
                dest &= 0x01FFFFFF;
                dest |= 0U - (dest & 0x01000000);
                BinaryPrimitives.WriteUInt32LittleEndian(operand, dest);
                i += 4;
            }
            else
            {
                // A skipped candidate: protect the byte at buffer[i + 4].
                prevMask |= 1 << 3;
            }
        }

        // Leave prevMask matching the first unprocessed byte, so the next call
        // needs no position state.
        int tail = i - prevPos;
        _prevMask = tail > 3 ? 0 : prevMask >> tail;
        return i;
    }

    /// <summary>True when the lowest 8 bits of <paramref name="b"/> are 0x00 or 0xFF.</summary>
    private static bool TestMsByte(uint b) => ((b + 1) & 0xFE) == 0;
}
