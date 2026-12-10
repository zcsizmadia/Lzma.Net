// SPDX-License-Identifier: 0BSD

using LzmaNet.Lzma;

namespace LzmaNet.Tests;

/// <summary>
/// Tests for <see cref="MicroLzma.Decode"/>. The first group builds frames with the
/// library's own LZMA encoder and runs everywhere; the interop group checks
/// against liblzma's <c>lzma_microlzma_encoder</c>/<c>lzma_microlzma_decoder</c>.
/// </summary>
public class MicroLzmaTests
{
    // ---- Test data and frame helpers ----

    /// <summary>Compressible text-like data: words from a small vocabulary.</summary>
    internal static byte[] TextData(int length, int seed)
    {
        string[] words =
        [
            "erofs", "cluster", "lzma", "range", "coder", "the", "of", "and", "dictionary",
            "match", "literal", "frame", "block", "superblock", "inode", "\n", "0x00", "kernel",
        ];
        var rng = new Random(seed);
        var data = new byte[length];
        int pos = 0;
        while (pos < length)
        {
            string w = words[rng.Next(words.Length)];
            for (int i = 0; i < w.Length && pos < length; i++)
                data[pos++] = (byte)w[i];
            if (pos < length)
                data[pos++] = (byte)' ';
        }
        return data;
    }

    internal static byte[] RandomData(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>
    /// Random block A, random block B, then A again: the repeat is a match at
    /// distance A + B that only a dictionary at least that large can use.
    /// </summary>
    internal static byte[] FarRepeatData(int aLength, int bLength, int seed)
    {
        byte[] a = RandomData(aLength, seed);
        byte[] b = RandomData(bLength, seed + 1);
        return [.. a, .. b, .. a];
    }

    /// <summary>
    /// Builds a MicroLZMA frame with the library's LZMA1 encoder: a plain LZMA stream
    /// (no end marker) whose leading 0x00 byte is replaced by the negated properties.
    /// </summary>
    internal static byte[] OwnFrame(byte[] input, int lc = 3, int lp = 0, int pb = 2,
                                    int dictSize = 1 << 16, int preset = 6)
    {
        var props = LzmaEncoderProperties.FromPreset(preset);
        props.Lc = lc;
        props.Lp = lp;
        props.Pb = pb;
        props.DictionarySize = dictSize;

        using var encoder = new LzmaEncoder(props);
        using var ms = new MemoryStream();
        encoder.Encode(input, ms);
        byte[] frame = ms.ToArray();
        if (frame[0] != 0x00)
            throw new InvalidOperationException("LZMA stream did not start with 0x00.");
        frame[0] = (byte)~props.PropertiesByte;
        return frame;
    }

    private static byte[] Decode(byte[] frame, int size, int dictSize, bool exactSize = true)
    {
        var output = new byte[size];
        int written = MicroLzma.Decode(frame, output, dictSize, exactSize);
        if (written != size)
            throw new InvalidOperationException($"Decode returned {written}, expected {size}.");
        return output;
    }

    private static bool DecodeSucceeds(byte[] frame, int size, int dictSize, bool exactSize, out byte[] output)
    {
        output = new byte[size];
        try
        {
            MicroLzma.Decode(frame, output, dictSize, exactSize);
            return true;
        }
        catch (LzmaDataErrorException)
        {
            return false;
        }
    }

    // ---- Round trips with the library's own encoder ----

    [Test]
    [Arguments(3, 0, 2)]
    [Arguments(0, 0, 0)]
    [Arguments(4, 0, 4)]
    [Arguments(0, 4, 0)]
    [Arguments(1, 2, 3)]
    public async Task Decode_OwnFrame_RoundTrips(int lc, int lp, int pb)
    {
        byte[] input = TextData(20_000, 1);
        byte[] frame = OwnFrame(input, lc, lp, pb);

        await Assert.That(Decode(frame, input.Length, 1 << 16).AsSpan().SequenceEqual(input)).IsTrue();
    }

    [Test]
    [Arguments(1)]
    [Arguments(100)]
    [Arguments(4096)]
    [Arguments(65_536)]
    public async Task Decode_OwnFrame_VariousSizes(int size)
    {
        foreach (byte[] input in new[] { TextData(size, size), RandomData(size, size) })
        {
            byte[] frame = OwnFrame(input);
            await Assert.That(Decode(frame, input.Length, 1 << 16).AsSpan().SequenceEqual(input)).IsTrue();
        }
    }

    [Test]
    public async Task Decode_EmptyFrame_DecodesToNothing()
    {
        byte[] frame = OwnFrame([]);
        await Assert.That(frame.Length).IsEqualTo(5);
        await Assert.That(MicroLzma.Decode(frame, Span<byte>.Empty, 4096)).IsEqualTo(0);
    }

    [Test]
    public async Task Decode_FirstByteIsNegatedProperties()
    {
        // 3/0/2 is the properties byte 0x5D, so MicroLZMA frames with the EROFS
        // defaults start with 0xA2.
        byte[] frame = OwnFrame(TextData(1000, 2));
        await Assert.That(frame[0]).IsEqualTo((byte)0xA2);
    }

    // ---- Inexact (prefix) decoding ----

    [Test]
    public async Task Decode_Inexact_EveryPrefixMatchesInput()
    {
        // Text data has long matches, so many prefix lengths end inside a match
        // and exercise the truncation.
        byte[] input = TextData(3000, 3);
        byte[] frame = OwnFrame(input);

        for (int size = 0; size <= input.Length; size++)
        {
            byte[] output = Decode(frame, size, 1 << 16, exactSize: false);
            if (!output.AsSpan().SequenceEqual(input.AsSpan(0, size)))
                throw new InvalidOperationException($"Prefix of {size} bytes differs.");
        }
        await Assert.That(true).IsTrue();
    }

    [Test]
    public async Task Decode_Inexact_IgnoresDataAfterThePrefix()
    {
        byte[] input = TextData(5000, 4);
        byte[] frame = OwnFrame(input);
        // Damage the tail of the frame: decoding a short prefix never reads it.
        frame[^1] ^= 0xFF;
        frame[^2] ^= 0xFF;

        byte[] output = Decode(frame, 100, 1 << 16, exactSize: false);
        await Assert.That(output.AsSpan().SequenceEqual(input.AsSpan(0, 100))).IsTrue();
    }

    [Test]
    public async Task Decode_Inexact_OutputLargerThanFrame_Throws()
    {
        byte[] input = TextData(1000, 5);
        byte[] frame = OwnFrame(input);

        await Assert.That(() => MicroLzma.Decode(frame, new byte[input.Length + 1], 1 << 16, exactSize: false))
            .Throws<LzmaDataErrorException>();
    }

    // ---- Exact-size checks ----

    [Test]
    public async Task Decode_Exact_TrailingByte_Throws()
    {
        byte[] input = TextData(1000, 6);
        byte[] frame = [.. OwnFrame(input), 0x00];

        await Assert.That(() => MicroLzma.Decode(frame, new byte[input.Length], 1 << 16))
            .Throws<LzmaDataErrorException>();
    }

    [Test]
    public async Task Decode_Exact_TruncatedFrame_Throws()
    {
        byte[] input = TextData(1000, 7);
        byte[] frame = OwnFrame(input);

        for (int cut = 1; cut <= Math.Min(frame.Length, 8); cut++)
        {
            byte[] truncated = frame.AsSpan(0, frame.Length - cut).ToArray();
            await Assert.That(() => MicroLzma.Decode(truncated, new byte[input.Length], 1 << 16))
                .Throws<LzmaDataErrorException>();
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(1)]
    [Arguments(-100)]
    public async Task Decode_Exact_WrongSize_Throws(int delta)
    {
        byte[] input = TextData(2000, 8);
        byte[] frame = OwnFrame(input);

        await Assert.That(() => MicroLzma.Decode(frame, new byte[input.Length + delta], 1 << 16))
            .Throws<LzmaDataErrorException>();
    }

    // ---- Header and argument validation ----

    [Test]
    public async Task Decode_EmptyInput_Throws()
    {
        await Assert.That(() => MicroLzma.Decode(ReadOnlySpan<byte>.Empty, new byte[1], 4096))
            .Throws<LzmaDataErrorException>();
    }

    [Test]
    public async Task Decode_ShorterThanInitSequence_Throws()
    {
        await Assert.That(() => MicroLzma.Decode(new byte[] { 0xA2, 0, 0, 0 }, Span<byte>.Empty, 4096))
            .Throws<LzmaDataErrorException>();
    }

    [Test]
    [Arguments((byte)225)] // properties byte out of range
    [Arguments((byte)0xFF)]
    [Arguments((byte)(4 + 9 * 1))] // lc=4, lp=1: lc + lp > 4
    [Arguments((byte)(8 + 9 * 0))] // lc=8: valid LZMA1, rejected by MicroLZMA
    public async Task Decode_InvalidProperties_Throws(byte props)
    {
        byte[] frame = [(byte)~props, 0, 0, 0, 0];
        await Assert.That(() => MicroLzma.Decode(frame, Span<byte>.Empty, 4096))
            .Throws<LzmaDataErrorException>();
    }

    [Test]
    public async Task Decode_NegativeDictionarySize_Throws()
    {
        byte[] frame = OwnFrame([]);
        await Assert.That(() => MicroLzma.Decode(frame, Span<byte>.Empty, -1))
            .Throws<ArgumentOutOfRangeException>();
    }

    // ---- Dictionary size ----

    [Test]
    public async Task Decode_DistanceBeyondDictionary_Throws()
    {
        // The repeat of A is 6000 + 10000 bytes back.
        byte[] input = FarRepeatData(6000, 10_000, 9);
        byte[] frame = OwnFrame(input, dictSize: 1 << 16);

        await Assert.That(Decode(frame, input.Length, 1 << 16).AsSpan().SequenceEqual(input)).IsTrue();
        await Assert.That(Decode(frame, input.Length, 16_000).AsSpan().SequenceEqual(input)).IsTrue();
        await Assert.That(() => MicroLzma.Decode(frame, new byte[input.Length], 8192))
            .Throws<LzmaDataErrorException>();
    }

    [Test]
    [Arguments(0, 4096)]
    [Arguments(1, 4096)]
    [Arguments(4096, 4096)]
    [Arguments(4097, 4112)]
    [Arguments(5000, 5008)]
    [Arguments(1 << 23, 1 << 23)]
    [Arguments(int.MaxValue, int.MaxValue)]
    public async Task EffectiveDictionarySize_MatchesLiblzmaRounding(int requested, int expected)
    {
        await Assert.That(MicroLzma.EffectiveDictionarySize(requested)).IsEqualTo(expected);
    }

    // ---- Interop with liblzma ----

    [Test]
    [RequiresLibLzma]
    [Arguments(1, false, 4096, 4096)]
    [Arguments(6, false, 4096, 1 << 16)]
    [Arguments(6, false, 16_384, 1 << 23)]
    [Arguments(9, false, 65_536, 1 << 23)]
    [Arguments(9, true, 4096, 8192)]
    [Arguments(9, true, 65_536, 1 << 17)]
    [Arguments(0, false, 1 << 20, 1 << 23)]
    public async Task Interop_LiblzmaFrames_DecodeExactly(int preset, bool extreme, int pclusterSize, int dictSize)
    {
        foreach (byte[] input in new[]
                 {
                     TextData(4 * pclusterSize, preset),
                     RandomData(pclusterSize + 100, preset),
                     FarRepeatData(pclusterSize / 2, pclusterSize / 4, preset),
                 })
        {
            byte[]? frame = LibLzma.Encode(input, pclusterSize, preset, extreme, 3, 0, 2, dictSize, out int consumed);
            await Assert.That(frame).IsNotNull();
            await Assert.That(frame!.Length).IsLessThanOrEqualTo(pclusterSize);

            byte[] expected = input.AsSpan(0, consumed).ToArray();
            await Assert.That(Decode(frame, consumed, dictSize).AsSpan().SequenceEqual(expected)).IsTrue();

            // Prefix decoding of the same frame, including a size likely to end
            // inside a match.
            foreach (int size in new[] { 0, 1, consumed / 3, consumed - 1 })
            {
                if (size < 0)
                    continue;
                byte[] prefix = Decode(frame, size, dictSize, exactSize: false);
                await Assert.That(prefix.AsSpan().SequenceEqual(expected.AsSpan(0, size))).IsTrue();
            }
        }
    }

    [Test]
    [RequiresLibLzma]
    [Arguments(0, 0, 0)]
    [Arguments(4, 0, 4)]
    [Arguments(0, 4, 0)]
    [Arguments(2, 2, 1)]
    public async Task Interop_LiblzmaFrames_AllPropertyShapes(int lc, int lp, int pb)
    {
        byte[] input = TextData(50_000, lc * 25 + lp * 5 + pb);
        byte[]? frame = LibLzma.Encode(input, 8192, 6, false, lc, lp, pb, 1 << 16, out int consumed);
        await Assert.That(frame).IsNotNull();

        await Assert.That(Decode(frame!, consumed, 1 << 16).AsSpan().SequenceEqual(input.AsSpan(0, consumed))).IsTrue();
    }

    [Test]
    [RequiresLibLzma]
    public async Task Interop_LiblzmaDecodesOwnFrames()
    {
        // Checks the frame construction the tests above rely on.
        byte[] input = TextData(30_000, 10);
        byte[] frame = OwnFrame(input);

        byte[]? decoded = LibLzma.Decode(frame, input.Length, exactSize: true, 1 << 16);
        await Assert.That(decoded).IsNotNull();
        await Assert.That(decoded!.AsSpan().SequenceEqual(input)).IsTrue();
    }

    [Test]
    [RequiresLibLzma]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Interop_CorruptFrames_SameVerdictAsLiblzma(bool farRepeat)
    {
        // Single-byte corruptions of a valid frame: Decode must accept exactly the
        // frames liblzma accepts, and produce the same bytes when it does. Far-repeat
        // data with a small dictionary also exercises the distance check.
        byte[] input = farRepeat ? FarRepeatData(3000, 3000, 11) : TextData(8000, 11);
        int dictSize = farRepeat ? 4096 : 1 << 16;
        int pclusterSize = farRepeat ? 16_384 : 4096;
        byte[]? frame = LibLzma.Encode(input, pclusterSize, 6, false, 3, 0, 2, 1 << 16, out int consumed);
        await Assert.That(frame).IsNotNull();

        var rng = new Random(12);
        int accepted = 0, rejected = 0;
        for (int i = 0; i < 400; i++)
        {
            byte[] corrupt = (byte[])frame!.Clone();
            corrupt[rng.Next(corrupt.Length)] ^= (byte)(1 << rng.Next(8));

            byte[]? reference = LibLzma.Decode(corrupt, consumed, exactSize: true, dictSize);
            bool ok = DecodeSucceeds(corrupt, consumed, dictSize, exactSize: true, out byte[] ours);

            if (ok != (reference is not null))
                throw new InvalidOperationException(
                    $"Iteration {i}: liblzma {(reference is null ? "rejected" : "accepted")} the frame, Decode {(ok ? "accepted" : "rejected")} it.");
            if (ok && !ours.AsSpan().SequenceEqual(reference))
                throw new InvalidOperationException($"Iteration {i}: outputs differ.");
            if (ok) accepted++; else rejected++;
        }

        await Assert.That(rejected).IsGreaterThan(0);
    }
}
