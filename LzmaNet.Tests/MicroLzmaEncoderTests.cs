// SPDX-License-Identifier: 0BSD

using LzmaNet.Lzma;

using static LzmaNet.Tests.MicroLzmaTests;

namespace LzmaNet.Tests;

/// <summary>
/// Tests for <see cref="MicroLzmaEncoder"/> and <see cref="MicroLzma.Encode"/>: frames
/// never exceed the output size, decode to exactly the consumed input, and (in the
/// interop group) are accepted by liblzma's decoder.
/// </summary>
public class MicroLzmaEncoderTests
{
    private static byte[] EncodeFrame(byte[] input, int outputSize, MicroLzmaOptions? options, out int consumed)
    {
        var output = new byte[outputSize];
        int written = MicroLzma.Encode(input, output, options, out consumed);
        return output.AsSpan(0, written).ToArray();
    }

    /// <summary>Checks the frame contract; throws with a description on failure.</summary>
    private static void CheckFrame(byte[] frame, int outputSize, byte[] input, int consumed, int dictSize)
    {
        if (frame.Length > outputSize)
            throw new InvalidOperationException($"Frame of {frame.Length} bytes exceeds the {outputSize}-byte output.");
        if (frame.Length < 5)
            throw new InvalidOperationException($"Frame of {frame.Length} bytes is shorter than the init sequence.");
        if (consumed < 0 || consumed > input.Length)
            throw new InvalidOperationException($"Consumed {consumed} of {input.Length} bytes.");

        var decoded = new byte[consumed];
        MicroLzma.Decode(frame, decoded, dictSize);
        if (!decoded.AsSpan().SequenceEqual(input.AsSpan(0, consumed)))
            throw new InvalidOperationException($"Frame does not decode to the first {consumed} input bytes.");
    }

    // ---- Basic contract ----

    [Test]
    [Arguments(0, false)]
    [Arguments(1, false)]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(4, false)]
    [Arguments(5, false)]
    [Arguments(6, false)]
    [Arguments(7, false)]
    [Arguments(8, false)]
    [Arguments(9, false)]
    [Arguments(0, true)]
    [Arguments(6, true)]
    [Arguments(9, true)]
    public async Task Encode_EveryPreset_FillsOutputAndRoundTrips(int preset, bool extreme)
    {
        var options = new MicroLzmaOptions { Preset = preset, Extreme = extreme, DictionarySize = 1 << 16 };
        byte[] text = TextData(100_000, preset);
        byte[] random = RandomData(10_000, preset);

        // More input than fits: the output is (nearly) filled.
        byte[] frame = EncodeFrame(text, 4096, options, out int consumed);
        CheckFrame(frame, 4096, text, consumed, options.DictionarySize);
        await Assert.That(consumed).IsLessThan(text.Length);
        await Assert.That(frame.Length).IsGreaterThan(4096 - 32);

        frame = EncodeFrame(random, 4096, options, out consumed);
        CheckFrame(frame, 4096, random, consumed, options.DictionarySize);
        await Assert.That(consumed).IsLessThan(4096);
        await Assert.That(consumed).IsGreaterThan(4000);

        // Everything fits.
        byte[] small = TextData(3000, preset);
        frame = EncodeFrame(small, 4096, options, out consumed);
        CheckFrame(frame, 4096, small, consumed, options.DictionarySize);
        await Assert.That(consumed).IsEqualTo(small.Length);
    }

    [Test]
    public async Task Encode_EveryOutputSize_StaysWithinLimit()
    {
        byte[] text = TextData(5000, 21);
        byte[] random = RandomData(500, 22);
        int frames = 0;
        foreach (var options in new[]
                 {
                     new MicroLzmaOptions { Preset = 1, DictionarySize = 4096 },
                     new MicroLzmaOptions { Preset = 6, DictionarySize = 4096 },
                 })
        {
            using var encoder = new MicroLzmaEncoder(options);
            for (int size = 6; size <= 300; size++)
            {
                foreach (byte[] input in new[] { text, random })
                {
                    var output = new byte[size];
                    int written = encoder.Encode(input, output, out int consumed);
                    CheckFrame(output.AsSpan(0, written).ToArray(), size, input, consumed, 4096);
                    frames++;
                }
            }
        }
        // CheckFrame throws on the first bad frame; this confirms the loops ran.
        await Assert.That(frames).IsEqualTo(2 * (300 - 6 + 1) * 2);
    }

    [Test]
    public async Task Encode_SixByteOutput_GivesValidFrame()
    {
        byte[] input = RandomData(100, 23);
        byte[] frame = EncodeFrame(input, 6, null, out int consumed);
        CheckFrame(frame, 6, input, consumed, 1 << 23);
        await Assert.That(frame.Length).IsLessThanOrEqualTo(6);
    }

    [Test]
    public async Task Encode_EmptyInput_GivesEmptyFrame()
    {
        byte[] frame = EncodeFrame([], 4096, null, out int consumed);
        await Assert.That(consumed).IsEqualTo(0);
        await Assert.That(frame.Length).IsEqualTo(5);
        await Assert.That(frame[0]).IsEqualTo((byte)0xA2);
        await Assert.That(MicroLzma.Decode(frame, Span<byte>.Empty, 4096)).IsEqualTo(0);
    }

    [Test]
    [Arguments(0)]
    [Arguments(5)]
    public async Task Encode_OutputUnderSixBytes_Throws(int size)
    {
        await Assert.That(() => MicroLzma.Encode(new byte[10], new byte[size], null, out _))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Encode_UsesTheGivenProperties()
    {
        var options = new MicroLzmaOptions { Lc = 0, Lp = 2, Pb = 1, DictionarySize = 1 << 16 };
        byte[] input = TextData(20_000, 24);
        byte[] frame = EncodeFrame(input, 8192, options, out int consumed);
        CheckFrame(frame, 8192, input, consumed, 1 << 16);
        await Assert.That(frame[0]).IsEqualTo((byte)~LzmaConstants.EncodeProperties(0, 2, 1));
    }

    // ---- Dictionary size ----

    [Test]
    [Arguments(4096, 0)]
    [Arguments(4096, 6)]
    [Arguments(65_536, 0)]
    [Arguments(65_536, 6)]
    [Arguments(65_536, 9)]
    public async Task Encode_NeverReachesPastTheDictionary(int dictSize, int preset)
    {
        var options = new MicroLzmaOptions { Preset = preset, DictionarySize = dictSize };
        foreach (int distance in new[] { dictSize - 1, dictSize, dictSize + 1, dictSize + 1000 })
        {
            // A block repeated at exactly `distance` bytes.
            byte[] input = FarRepeatData(Math.Min(2000, distance / 2), distance - Math.Min(2000, distance / 2), distance);
            byte[] frame = EncodeFrame(input, 1 << 20, options, out int consumed);
            await Assert.That(consumed).IsEqualTo(input.Length);
            // Decode enforces the dictionary size, so this fails if any match
            // reaches further back than dictSize.
            CheckFrame(frame, 1 << 20, input, consumed, dictSize);
        }
    }

    // ---- Determinism and reuse ----

    [Test]
    public async Task Encode_IsDeterministic_AcrossReuseAndOptionChanges()
    {
        byte[] input = TextData(60_000, 25);
        var a = new MicroLzmaOptions { Preset = 6, DictionarySize = 1 << 16 };
        var b = new MicroLzmaOptions { Preset = 1, DictionarySize = 1 << 15 };

        byte[] refA = EncodeFrame(input, 4096, a, out int consumedA);
        byte[] refB = EncodeFrame(input, 4096, b, out int consumedB);

        using var encoder = new MicroLzmaEncoder();
        var output = new byte[4096];
        for (int round = 0; round < 3; round++)
        {
            encoder.Options = a;
            int written = encoder.Encode(input, output, out int consumed);
            await Assert.That(consumed).IsEqualTo(consumedA);
            await Assert.That(output.AsSpan(0, written).SequenceEqual(refA)).IsTrue();

            encoder.Options = b;
            written = encoder.Encode(input, output, out consumed);
            await Assert.That(consumed).IsEqualTo(consumedB);
            await Assert.That(output.AsSpan(0, written).SequenceEqual(refB)).IsTrue();

            // A different output size in between must not disturb the next call.
            encoder.Encode(input, new byte[100], out _);
        }
    }

    [Test]
    public async Task Encode_AfterDispose_Throws()
    {
        var encoder = new MicroLzmaEncoder();
        encoder.Dispose();
        await Assert.That(() => encoder.Encode(new byte[10], new byte[100], out _))
            .Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task LzmaEncoder_NormalEncodeAfterLimitedEncode_IsComplete()
    {
        // The output-limit state must not leak into the next unlimited encode.
        var props = LzmaEncoderProperties.FromPreset(6);
        props.DictionarySize = 1 << 16;
        using var encoder = new LzmaEncoder(props);
        byte[] input = TextData(50_000, 26);

        encoder.EncodeLimited(input, new byte[1000 + LzmaEncoder.OutLimitSlack], 1000, out int consumed);
        await Assert.That(consumed).IsLessThan(input.Length);

        using var ms = new MemoryStream();
        encoder.Encode(input, ms);
        byte[] frame = ms.ToArray();
        frame[0] = (byte)~props.PropertiesByte;
        var decoded = new byte[input.Length];
        MicroLzma.Decode(frame, decoded, 1 << 16);
        await Assert.That(decoded.AsSpan().SequenceEqual(input)).IsTrue();
    }

    // ---- Option validation ----

    [Test]
    [Arguments(-1, 3, 0, 2, 4096)]
    [Arguments(10, 3, 0, 2, 4096)]
    [Arguments(6, 5, 0, 2, 4096)]
    [Arguments(6, 3, 2, 2, 4096)]   // lc + lp = 5
    [Arguments(6, 3, 0, 5, 4096)]
    [Arguments(6, 3, 0, 2, 4095)]
    [Arguments(6, 3, 0, 2, (1 << 29) + 1)]
    public async Task Options_OutOfRange_Throw(int preset, int lc, int lp, int pb, int dictSize)
    {
        var options = new MicroLzmaOptions { Preset = preset, Lc = lc, Lp = lp, Pb = pb, DictionarySize = dictSize };
        await Assert.That(() => options.Validate()).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => MicroLzma.Encode(new byte[10], new byte[100], options, out _))
            .Throws<ArgumentOutOfRangeException>();
    }

    // ---- Interop with liblzma ----

    [Test]
    [RequiresLibLzma]
    [Arguments(0, false, 4096, 4096)]
    [Arguments(1, false, 4096, 1 << 16)]
    [Arguments(6, false, 4096, 8192)]
    [Arguments(6, false, 16_384, 1 << 23)]
    [Arguments(9, false, 65_536, 1 << 17)]
    [Arguments(9, true, 4096, 8192)]
    [Arguments(6, false, 1 << 20, 1 << 23)]
    public async Task Interop_LiblzmaDecodesOurFrames(int preset, bool extreme, int pclusterSize, int dictSize)
    {
        var options = new MicroLzmaOptions { Preset = preset, Extreme = extreme, DictionarySize = dictSize };
        using var encoder = new MicroLzmaEncoder(options);
        foreach (byte[] input in new[]
                 {
                     TextData(4 * pclusterSize, preset),
                     RandomData(pclusterSize + 100, preset),
                     FarRepeatData(pclusterSize / 2, pclusterSize / 4, preset),
                 })
        {
            var output = new byte[pclusterSize];
            int written = encoder.Encode(input, output, out int consumed);
            byte[] frame = output.AsSpan(0, written).ToArray();

            byte[]? decoded = LibLzma.Decode(frame, consumed, exactSize: true, dictSize);
            await Assert.That(decoded).IsNotNull();
            await Assert.That(decoded!.AsSpan().SequenceEqual(input.AsSpan(0, consumed))).IsTrue();
        }
    }

    [Test]
    [RequiresLibLzma]
    [Arguments(0, 0, 0)]
    [Arguments(4, 0, 4)]
    [Arguments(0, 4, 0)]
    [Arguments(2, 2, 1)]
    public async Task Interop_LiblzmaDecodesOurFrames_AllPropertyShapes(int lc, int lp, int pb)
    {
        var options = new MicroLzmaOptions { Lc = lc, Lp = lp, Pb = pb, DictionarySize = 1 << 16 };
        byte[] input = TextData(50_000, lc * 25 + lp * 5 + pb);
        byte[] frame = EncodeFrame(input, 8192, options, out int consumed);

        byte[]? decoded = LibLzma.Decode(frame, consumed, exactSize: true, 1 << 16);
        await Assert.That(decoded).IsNotNull();
        await Assert.That(decoded!.AsSpan().SequenceEqual(input.AsSpan(0, consumed))).IsTrue();
    }

    [Test]
    [RequiresLibLzma]
    [Arguments(1, 4096)]
    [Arguments(6, 4096)]
    [Arguments(6, 65_536)]
    [Arguments(9, 16_384)]
    public async Task Interop_FillsAboutAsMuchAsLiblzma(int preset, int pclusterSize)
    {
        // The parsers differ, so the amounts differ; but a frame should hold about
        // as much input as liblzma's. (Ours is typically within a few percent.)
        byte[] input = TextData(20 * pclusterSize, 27);
        var options = new MicroLzmaOptions { Preset = preset, DictionarySize = 1 << 16 };
        EncodeFrame(input, pclusterSize, options, out int ours);
        LibLzma.Encode(input, pclusterSize, preset, false, 3, 0, 2, 1 << 16, out int theirs);

        await Assert.That((double)ours / theirs).IsGreaterThan(0.9);
    }
}
