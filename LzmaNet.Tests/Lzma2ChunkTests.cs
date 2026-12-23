// SPDX-License-Identifier: 0BSD

using LzmaNet.Lzma;
using LzmaNet.Lzma2;

namespace LzmaNet.Tests;

/// <summary>
/// The LZMA2 encoder ends a chunk at 2 MiB of input or just short of 64 KiB of output,
/// as liblzma does, and stores data that expands in pieces of at most 64 KiB.
/// </summary>
public class Lzma2ChunkTests
{
    private static List<(bool Stored, int Uncompressed, int Compressed)> Chunks(byte[] lzma2)
    {
        var chunks = new List<(bool, int, int)>();
        int pos = 0;
        while (lzma2[pos] != 0)
        {
            int control = lzma2[pos];
            int low = ((lzma2[pos + 1] << 8) | lzma2[pos + 2]) + 1;
            if (control < 0x80)
            {
                chunks.Add((true, low, low));
                pos += 3 + low;
                continue;
            }
            int compressed = ((lzma2[pos + 3] << 8) | lzma2[pos + 4]) + 1;
            chunks.Add((false, ((control & 0x1F) << 16) + low, compressed));
            pos += (control >= 0xC0 ? 6 : 5) + compressed;
        }
        return pos == lzma2.Length - 1 ? chunks : throw new InvalidDataException("Data after the end marker.");
    }

    private static byte[] Encode(byte[] data, int preset, int dictSize = 1 << 20)
    {
        var props = LzmaEncoderProperties.FromPreset(preset);
        props.DictionarySize = dictSize;
        using var encoder = new Lzma2Encoder(props);
        using var output = new MemoryStream();
        encoder.Encode(data, output);
        return output.ToArray();
    }

    /// <summary>Stretches of zeros, repeats, skewed bytes and noise, 1 byte to 200 KB long.</summary>
    private static byte[] Mixed(int length, int seed)
    {
        var rng = new Random(seed);
        byte[] data = new byte[length];
        for (int pos = 0; pos < length;)
        {
            int n = Math.Min(length - pos, 1 << rng.Next(18));
            int kind = rng.Next(4), distance = 1 + rng.Next(Math.Max(pos, 1));
            for (int i = 0; i < n; i++, pos++)
                data[pos] = kind switch
                {
                    0 => 0,
                    1 => pos >= distance ? data[pos - distance] : (byte)7,
                    2 => (byte)(rng.Next(16) * rng.Next(16)),
                    _ => (byte)rng.Next(256),
                };
        }
        return data;
    }

    [Test]
    [Arguments(0)]
    [Arguments(3)]
    [Arguments(6)]
    public async Task CompressibleData_UsesChunksOf2MiB(int preset)
    {
        var chunks = Chunks(Encode(new byte[(5 << 20) + 1000], preset));
        await Assert.That(string.Join(",", chunks.Select(c => c.Uncompressed)))
            .IsEqualTo($"{2 << 20},{2 << 20},{(1 << 20) + 1000}");
    }

    [Test]
    [Arguments(0)]
    [Arguments(6)]
    public async Task LimitedByOutput_ChunksEndShortOf64KiB(int preset)
    {
        var rng = new Random(5);
        byte[] data = new byte[2 << 20];
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)rng.Next(64); // 6 bits a byte, no matches to speak of

        var chunks = Chunks(Encode(data, preset));
        await Assert.That(chunks.Any(c => c.Stored)).IsFalse();
        foreach (var chunk in chunks.Take(chunks.Count - 1))
        {
            await Assert.That(chunk.Compressed).IsGreaterThan(56 * 1024);
            await Assert.That(chunk.Uncompressed).IsGreaterThan(64 * 1024);
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(6)]
    public async Task Noise_IsStoredIn64KiBPieces(int preset)
    {
        byte[] data = new byte[(1 << 20) + 5000];
        new Random(6).NextBytes(data);
        var chunks = Chunks(Encode(data, preset));
        await Assert.That(chunks.All(c => c.Stored)).IsTrue();
        await Assert.That(chunks.Take(16).All(c => c.Uncompressed == 65536)).IsTrue();
    }

    // Small dictionaries make the hash chain's window slide while chunks and feeds overlap.
    [Test]
    [Arguments(0, 4096)]
    [Arguments(0, 1 << 18)]
    [Arguments(1, 65536)]
    [Arguments(3, 1 << 20)]
    [Arguments(4, 65536)]
    [Arguments(6, 1 << 20)]
    public async Task MixedData_RoundTrips(int preset, int dictSize)
    {
        for (int seed = 0; seed < 4; seed++)
        {
            byte[] data = Mixed(3_000_000 + seed, seed);
            byte[] xz = XzCompressor.Compress(data, new XzCompressOptions
            {
                Preset = preset, DictionarySize = dictSize, BlockSize = 1 << 24,
            });
            await Assert.That(XzCompressor.Decompress(xz).AsSpan().SequenceEqual(data)).IsTrue();
            foreach (var chunk in Chunks(Encode(data, preset, dictSize)))
                await Assert.That(chunk.Stored || chunk.Compressed < chunk.Uncompressed).IsTrue();
        }
    }

    [Test, RequiresXz]
    [Arguments(0)]
    [Arguments(3)]
    [Arguments(6)]
    public async Task MixedData_DecodesWithXz(int preset)
    {
        byte[] data = Mixed(6_000_000, 11);
        byte[] xz = XzCompressor.Compress(data, new XzCompressOptions { Preset = preset, BlockSize = 1 << 24 });
        await Assert.That(StreamingDecoderTests.Xz("-dc", xz).AsSpan().SequenceEqual(data)).IsTrue();
    }

    // A chunk appended whole would grow the finder's buffer past its window and slack.
    [Test]
    public async Task HashChain_IsFedInPieces_SoItsBufferDoesNotGrow()
    {
        var props = LzmaEncoderProperties.FromPreset(0);
        using var encoder = new Lzma2Encoder(props);
        int before = encoder.MatchFinderBufferLength;
        encoder.Encode(Mixed(8 << 20, 3), Stream.Null);
        encoder.Encode(new byte[8 << 20], Stream.Null);
        await Assert.That(encoder.MatchFinderBufferLength).IsEqualTo(before);
    }
}
